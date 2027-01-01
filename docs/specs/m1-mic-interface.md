# M1 送信プログラムと仮想マイクの受け渡し仕様

[開発計画](../development-plan.md) · [仮想マイクの土台](m0-driver-source.md) · [テスト音の仕様](m0-test-tone.md) · 版 1（2026-12-27）

**状態**　設計のみ。Codexのレビュー2回（重大7件、中11件、軽微4件）とAntigravityの再レビュー（重大4件、中3件、軽微1件）の指摘を反映した。実装も実機での確認も行っていない。[#8](https://github.com/harmowood/hw-sound-mix-transfer/issues/8)

C#の送信プログラム（[#10](https://github.com/harmowood/hw-sound-mix-transfer/issues/10)）とC++のドライバー（[#9](https://github.com/harmowood/hw-sound-mix-transfer/issues/9)）を、別々に実装できるようにする。ドライバーの土台は、コミット bc62075 のsimpleaudiosample。

## 決定の要約

| 項目 | 決定 |
| --- | --- |
| 形式 | 48,000 Hz、モノラル、16ビット符号付きPCM、リトルエンディアン。これ以外は受け付けない |
| 受け渡し | ドライバーが専用の制御デバイスを1つ作り、送信側が `DeviceIoControl` で音を書き込む |
| 待ち行列 | ドライバー側に9,600フレーム（200 ms） |
| 速さの基準 | ドライバーが録音側へ渡した量。送信側は待ち行列の残りを見て補充する |
| 足りないとき | 足りない分だけ無音。直前の音を繰り返さない |
| 録音されていないとき | 音をためない。書き込みは0フレームの受理になる |
| 同時に送れる数 | 1つのプログラムだけ |
| 切断・異常終了 | 待ち行列を直ちに空にし、無音に戻る |
| 録音の区切り | 録音が始まるたびに番号を増やす。前の番号を付けた書き込みは受け取らない |

1フレームは1サンプル、2バイト。

**この方法にした理由**　異常終了するとWindowsがハンドルを閉じるため、ドライバーが切断を検出できる（ハンドルを複製・継承した場合は、最後の1つが閉じたとき。送信側はどちらも行わない）。共有メモリは速いが、範囲の検査と切断の検出が難しい。オーディオ用のプロパティで渡す方法では、送信側の終了を直接には検出できない。コピーの負荷は毎秒96 KBで、M1では問題にならない見込み。

## 制御デバイス

| 項目 | 値 |
| --- | --- |
| デバイス名 | `\Device\HwSoundMixMic1` |
| 送信側が開く名前 | `\\.\HwSoundMixMic1` |
| 作成 | `IoCreateDeviceSecure`、このデバイス専用のクラスGUID、`FILE_DEVICE_SECURE_OPEN`、`Exclusive = FALSE`、`DO_BUFFERED_IO` |
| 種類（`DeviceType`） | `0x8A5D` |
| 公開 | `\DosDevices\HwSoundMixMic1` からのシンボリックリンク |
| 権限（SDDL） | `D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;IU)` |

- SYSTEMと管理者のほか、対話的にログオンした利用者（リモートデスクトップを含む）が管理者権限なしで開ける。ネットワーク経由の利用者には許可しない。
- 開くときは読み書き両方を要求し、共有モードは0とする。すでに接続があれば、ドライバーが `STATUS_SHARING_VIOLATION` で断る。`\\.\HwSoundMixMic1\名前` のような後ろに続く名前も断る。

### 作成から削除まで

| 時点 | 動作 |
| --- | --- |
| 最初の開始 | フィルターの登録がすべて成功してから、デバイス、シンボリックリンクの順に作り、最後に受付を始める。作った直後に実際の `DeviceType` を確かめ、`0x8A5D` でない場合や `DO_EXCLUSIVE` が付いた場合は失敗とする（レジストリの設定で変わりうるため）。`DO_DEVICE_INITIALIZING` は、受付を始めるときに自分で外す。音声側のデバイスの `DeviceType` が `0x8A5D` でないことも確かめる。途中で失敗したら作ったものを逆順に消し、仮想マイクの開始も失敗にする |
| 停止、突然の取り外し | 受付を止め、接続を無効にし、待ち行列を空にする。制御デバイスは残す |
| 停止後の再開 | 残した制御デバイスを使い、受付を再開する |
| 削除 | 受付を止め、シンボリックリンクを消してから、`IoDeleteDevice` を一度だけ呼ぶ。`DriverUnload` まで先送りしない |

- 制御デバイスを作った音声側のデバイス（FDO）を記録し、停止、再開、取り外し、削除で操作するのは、そのデバイスと一致するときだけにする。2台目の追加や開始の失敗で、使用中の制御デバイスを消さないため。
- 停止や取り外しの前に開いたハンドルは、再開した後も無効のままとし、新しい接続に影響させない。閉じることだけはいつでもできる。停止前に作られた録音のストリームも同じで、再開した後はRUNにできない。
- 古いハンドルが残ったまま削除と再導入を行い、同じ名前で作れない場合は、仮想マイクの開始を失敗にする。古いプログラムを終了してからやり直す。
- サンプルのPortClsとWDFの終了処理の順序は変えない。

### 既存の処理との分離

portclsは、ドライバー全体の要求の入口（`MajorFunction`）を使う。制御デバイスへの要求がportclsへ渡ると、デバイス拡張を取り違えてシステムが停止するおそれがある。

1. `PcInitializeAdapterDriver` とサンプルの `PnpHandler` の設定がどちらも済んだ後に、全種類の `MajorFunction` の値を保存し、自作の振り分け関数に替える。
2. 宛先の `DEVICE_OBJECT` の `DeviceType` が `0x8A5D` なら、制御デバイス宛てとする。現在のポインターとの比較では、削除待ちの古いデバイスへの要求を取り違える。
3. 制御デバイス宛てなら自作の処理だけで完了させる。扱うのは作成、クリーンアップ、クローズ、デバイス制御で、残りはすべて `STATUS_INVALID_DEVICE_REQUEST` にする。
4. それ以外のデバイス宛てなら、保存した元の関数へそのまま渡す。サンプルの `PnpHandler` の動作は保つ。
5. `FastIoDispatch` が設定されている場合、元の表は書き換えず、複製した表に差し替える。元の表で設定されているすべての項目で宛先を確かめ、制御デバイス宛てなら `FALSE` を返して通常の要求へ戻す（戻り値のない項目は何もしない。`NTSTATUS` を返す項目では `FALSE` が成功の意味になるため、`STATUS_INVALID_DEVICE_REQUEST` を返す）。音声側は元の処理を呼ぶ。

## 命令

すべてその場で完了し、待たせない。送信側は重複（オーバーラップ）I/Oを使わない。

| 名前 | 値 | 必要な権限 | 入力 | 出力 |
| --- | --- | --- | --- | --- |
| `CONNECT` | `0x8A5DA004` | 書き込み | `ConnectRequest` | `Status` |
| `STATUS` | `0x8A5D6008` | 読み取り | なし | `Status` |
| `WRITE` | `0x8A5DA00C` | 書き込み | `WriteHeader` と音声 | `Status` |

値は `CTL_CODE(0x8A5D, 番号, METHOD_BUFFERED, 権限)` で、番号は順に `0x801`、`0x802`、`0x803`。

### データの並び

構造体の整数の項目はすべて符号なし、リトルエンディアン。隙間はない。32ビットと64ビットのプログラムで同じになる。

**`ConnectRequest`（24バイト）**

| 位置 | 型 | 名前 | 値 |
| ---: | --- | --- | --- |
| 0 | u32 | `size` | 24 |
| 4 | u32 | `version` | 1 |
| 8 | u32 | `sampleRate` | 48000 |
| 12 | u32 | `channels` | 1 |
| 16 | u32 | `bitsPerSample` | 16 |
| 20 | u32 | `reserved` | 0 |

**`WriteHeader`（12バイト）**　直後に `frameCount` 個の16ビットサンプルが続く。

| 位置 | 型 | 名前 | 値 |
| ---: | --- | --- | --- |
| 0 | u32 | `size` | 12 |
| 4 | u32 | `frameCount` | 1〜4,800 |
| 8 | u32 | `captureGeneration` | 送ろうとしている録音の番号 |

**`Status`（56バイト）**

| 位置 | 型 | 名前 | 内容 |
| ---: | --- | --- | --- |
| 0 | u32 | `size` | 56 |
| 4 | u32 | `version` | 1 |
| 8 | u32 | `capturing` | 録音側が動作中なら1、それ以外は0 |
| 12 | u32 | `captureGeneration` | 録音が始まるたびに1増える。0は一度も始まっていない |
| 16 | u32 | `queuedFrames` | 待ち行列に残るフレーム数 |
| 20 | u32 | `capacityFrames` | 9,600 |
| 24 | u32 | `acceptedFrames` | 今回の `WRITE` で受け取った数。ほかの命令では0 |
| 28 | u32 | `reserved` | 0 |
| 32 | u64 | `consumedFrames` | 今回の接続で、録音側へ渡した送信音のフレーム数 |
| 40 | u64 | `silenceFrames` | 今回の接続で、録音中に補った無音のフレーム数 |
| 48 | u64 | `overrunFrames` | 今回の接続で、処理の遅れにより、録音側が受け取れなかった区間のフレーム数 |

`captureGeneration` は上限を超えたら1に戻す。`silenceFrames` と `overrunFrames` は、接続または録音開始の後、1フレーム以上を受け取った最初の `WRITE` から数える。その前に完了した区間は `overrunFrames` に入れない。合計は次に接続するまで消さない。

## ドライバーが検査する項目

上から順に検査し、最初に当てはまったものを返す。エラーのときは、待ち行列も数値も変えない。

| 対象 | 条件 | NTSTATUS | C#で見える番号 |
| --- | --- | --- | ---: |
| 作成 | 後ろに名前が続く | `STATUS_OBJECT_NAME_NOT_FOUND` | 2 |
| 作成 | 仮想マイクが停止中か取り外し中 | `STATUS_DEVICE_REMOVED` | 1617 |
| 作成 | 読み書きの両方を要求していない | `STATUS_ACCESS_DENIED` | 5 |
| 作成 | 共有モードが0でない | `STATUS_INVALID_PARAMETER` | 87 |
| 作成 | ほかのハンドルが接続枠を使用中 | `STATUS_SHARING_VIOLATION` | 32 |
| 全命令 | 仮想マイクが停止中か取り外し中、または停止前に開いたハンドル（再開後も同じ） | `STATUS_DEVICE_REMOVED` | 1617 |
| 全命令 | 接続枠を持たないハンドル | `STATUS_INVALID_DEVICE_STATE` | 22 |
| 全命令 | 知らない命令 | `STATUS_INVALID_DEVICE_REQUEST` | 1 |
| 全命令 | 出力の長さが56バイト未満 | `STATUS_BUFFER_TOO_SMALL` | 122 |
| `CONNECT` | 入力の長さか `size` が24でない | `STATUS_INVALID_BUFFER_SIZE` | 1784 |
| `CONNECT` | `version` が1でない | `STATUS_REVISION_MISMATCH` | 1306 |
| `CONNECT` | 形式が決定と違う | `STATUS_NOT_SUPPORTED` | 50 |
| `CONNECT` | `reserved` が0でない | `STATUS_INVALID_PARAMETER` | 87 |
| `CONNECT` | すでに接続済み | `STATUS_INVALID_DEVICE_STATE` | 22 |
| `STATUS`、`WRITE` | `CONNECT` がまだ成功していない | `STATUS_INVALID_DEVICE_STATE` | 22 |
| `STATUS` | 入力がある | `STATUS_INVALID_BUFFER_SIZE` | 1784 |
| `WRITE` | 入力が12バイト未満、または `size` が12でない | `STATUS_INVALID_BUFFER_SIZE` | 1784 |
| `WRITE` | `frameCount` が0、または4,800を超える | `STATUS_INVALID_PARAMETER` | 87 |
| `WRITE` | 入力の長さが `12 + frameCount × 2` と一致しない | `STATUS_INVALID_BUFFER_SIZE` | 1784 |

- `frameCount` の上限を確かめてから掛け算をする。
- 入出力は同じメモリを使う。音声を待ち行列へ写し終えてから `Status` を書く。返す長さは、成功なら56バイト、失敗なら0。
- 作成時の読み書きの要求は、`DesiredAccess` に `FILE_READ_DATA` と `FILE_WRITE_DATA` の両方があるかで確かめる。`GENERIC_READ` などは、ドライバーに届く前に変換される。
- 権限（SDDL）に合わない場合は、この表より前にWindowsが断る。
- `captureGeneration` が今の録音と違う `WRITE` はエラーにせず、成功、`acceptedFrames` は0とし、今の `Status` を返す。
- 番号はWindows 11で変換関数を実行して確かめた。

## 動作

### 待ち行列

- 待ち行列、接続、録音の状態を1つのスピンロックで守る。録音側の位置のロックと両方使うときは、位置、待ち行列の順に取り、逆順にしない。
- 接続の持ち主は `FILE_OBJECT` で識別する。持ち主と接続の確認、録音の番号の確認、待ち行列の変更、`Status` の作成を、同じロックの中で行う。要求の完了はロックを放した後に行う。
- クリーンアップは、持ち主と一致した場合だけ接続を解除する。遅れて届いたクローズは、新しい接続に触れない。
- 録音側の処理は高いIRQLで動く。待ち行列の処理はページングされないメモリに置き、確保、待機、ファイル書き込み、処理ごとのログ出力をしない。
- 待ち行列の実体はドライバー内に固定で確保する。デバイスや録音ストリームの解放後に参照することがないようにするため。

| 出来事 | 動作 |
| --- | --- |
| `CONNECT` 成功 | 待ち行列を空にし、`consumedFrames`、`silenceFrames`、`overrunFrames` を0にする。`captureGeneration` は変えない |
| 録音開始（RUNになる） | 待ち行列を空にし、`captureGeneration` を1増やし、`capturing` を1にする |
| 録音中に音を渡す | 待ち行列の先頭から渡す。足りない分は0を書き、`silenceFrames` に加える |
| 録音停止（RUN以外になる） | 最後の位置更新の後で `capturing` を0にし、待ち行列を空にする |
| 録音中の `WRITE` | 空きに入る分だけ先頭から受け取る。入らない分は捨てず、`acceptedFrames` で知らせる |
| 録音していないときの `WRITE` | 成功とし、`acceptedFrames` は0。何もためない |
| 正常な切断、異常終了 | クリーンアップで待ち行列を空にし、接続枠を空ける。直後に再接続できる |
| 取り外し | 待ち行列を空にし、以後の命令を断る。開いたままのハンドルがあっても安全に閉じられる |

- 録音側のバッファーには、渡すフレーム数の全体を毎回書く。書き残すと、一周前の音が再び録音される。
- 録音側のバッファーは、確保したときに全体を0にする。
- すでに録音側のバッファーへ渡した音は取り消せない。切断の後に残る音は、録音側のバッファーの長さまで。
- 接続がなくても録音デバイスは動作し、無音を返す。

### サンプルから直す録音側の処理

サンプルのままでは、次の5つの場面で古い音、欠落、システムの停止が起こりうる。待ち行列を空にするだけでは防げない。

1. **状態の切り替え**　RUNにするときは、位置のロックの中で時刻、録音の番号、状態を確定してからタイマーを始める。RUNを抜けるときは、位置のロックの中で最後の位置更新、状態の変更、待ち行列の消去を行い、ロックの外（PASSIVE_LEVEL）でタイマーの取り消しと実行中のDPCの完了を待つ。DPCは、最初にRUNかどうかを確かめ、違えば何もしない。すでにRUNのときのRUNの要求は、何もせず成功とする。RUNを抜ける処理は、PAUSE、ACQUIRE、STOPのどれへ移るときも、RUNのままストリームが破棄されるときも行う。
2. **前の録音の残り**　PAUSEにするときは、書き込み途中の区間と、完了していてもOSへまだ返していない区間を0で上書きする。録音の末尾が最大で循環バッファー1周分だけ無音になるが、古い音を残さないことを優先する。STOPにするときは、バッファー全体を0にし、位置と通知番号に加えて、繰り越した時間と端数（`m_hnsDPCTimeCarryForward` など）も0に戻す。
3. **DPCの遅れ**　サンプルは、遅れた時間の分だけ音を進める一方、完了の通知番号を1しか進めない。完了した区間の数は、書き終えたフレーム数を1区間のフレーム数で割って求める。完了した区間の数と、次に返すはずの番号を64ビットで持ち、どちらもSTOPで0に戻す。`GetReadPacket` は、位置、待ち行列の順にロックを取り、完了した数が次の番号以下なら `STATUS_DEVICE_NOT_READY` を返す。そうでなければ「完了した区間の数 − 1」を返し、次の番号からそこまでに飛ばした区間のうち、数え始めた後に完了したもののフレーム数を `overrunFrames` に加える。最初の呼び出しも同じ扱いにする。何回の更新に分かれて遅れても同じ結果になる。通知の間隔もフレーム数で管理し、ミリ秒への切り捨てによるずれを残さない。
4. **バッファーの大きさ**　通知を使う場合、通知の回数が0、または1区間が1フレームに満たない要求は断り、全体の大きさを「通知の回数 × 1フレーム」の倍数に切り下げる。通知を使わない場合は、区間の計算と通知タイマーを使わず、PAUSEではバッファー全体を0にする。ロックを持つ間の処理量を抑えるため、全体が2秒（96,000フレーム）を超える要求は `STATUS_INSUFFICIENT_RESOURCES` で断る。
5. **通知先の一覧**　登録、解除、DPCでの走査を、すべて位置のロックで守る。メモリの確保はロックの前、解放はロックの後に行う。ロックを持つ関数は、ページングされる領域（`PAGE`）に置かない。

区間、位置、通知番号の計算はWDKに依存しない部品に分け、導入せずにテストする。

### 送信側

すべての応答で、最初に形式を検査する（手順8）。

1. 接続し、`capturing` が1になるまで `STATUS` を10 ms以上の間隔で確かめる。待っている間は音を作らない。
2. 録音が始まったら、その `captureGeneration` を覚え、指定された秒数だけ待つ。この間は無音になり、`STATUS` での確認を続ける。
3. 約10 msごとに、`queuedFrames` が4,800（100 ms）になるように補充する。受け取られなかった分は、次の回に続きから送る。
4. `WRITE` には、手順2で覚えた番号を付ける。番号を覚えた後のすべての応答（手順2で待つ間を含む）で、`capturing` と `captureGeneration` を確かめる。0になるか番号が変わったら、残りを送らずに失敗とする。続きから再開しない。
5. 1フレーム以上を受け取られた最初の応答を基準とし、最後のフレームが受け取られるまでに `silenceFrames` が増えたら、音切れとして失敗にする。`overrunFrames` が増えても送信を続け、送り終わりの確認まで増分を記録する。すべてのフレームが受け取られる前に、待ち行列に音があるのに `consumedFrames` が1秒間増えなければ、停滞（`STALLED`）として失敗にする。
6. 最後まで送ったら、`queuedFrames` が0になり、`consumedFrames` が送った数と一致するまで待ってから閉じる。待つ間も手順4の確認を続ける。1秒たっても満たさなければ `DRAIN_TIMEOUT` とする。待つ間に補われた無音は音切れに数えない。
7. 利用者が止めたときは、待たずに閉じる。
8. 応答の長さ、`size`、`version`、`reserved`、`capacityFrames` が仕様と違う場合や、`acceptedFrames` が送った数を、`queuedFrames` が容量を超える場合は、不正な応答として失敗にする。次の場合も同じ。
   - `capturing` が0と1以外、または1なのに `captureGeneration` が0
   - `WRITE` 以外で `acceptedFrames` が0でない
   - 3つの累積の数が前の応答より減った、または `consumedFrames` が受け取られた合計を超えた
   - `WRITE` の応答で `capturing` が1、録音の番号が一致し、待ち行列に空きがあるのに、`acceptedFrames` が0

手順8の形式・累計検査を最優先する（`PROTOCOL`）。手順5の基準より前も逆行を検査する。基準以降の正常な応答で差分を集計してから、取り消し、`INTERRUPTED`、`UNDERRUN`、送信中の `STALLED` または消費待ちの `DRAIN_TIMEOUT` を判定する。通信失敗もその時点で終了し、最後の正常応答までの統計を残す。全量受理、残量0、消費量と送信量の一致をすべて確認できた場合に限り、あふれがあれば `OVERRUN`（終了コード1）を返す。消費待ち中の不足は集計せず、あふれは最後の確認応答も含める。消費後にOSが読み損ねた音は録音の解析で別に調べる。

100 msは音切れを避けるためのM1の値。遅延はM1の合否に含めず、M2以降で見直す。

## 録音デバイス

- 録音デバイスはマイク1本だけ。スピーカー、ファイル保存、正弦波の生成は取り除く。
- 形式は上の1種類、信号処理モードはサンプルと同じRAWだけにする。録音アプリが別の形式を求めた場合の変換はWindowsの共有モードに任せ、排他モードでは48 kHz・モノラル・16ビットだけに応じる。
- 種類はマイクアレイではなく通常のマイク（`KSNODETYPE_MICROPHONE`）とし、アレイ専用の情報を外す。
- 音量とミュートのノードを外す。サンプルでは操作しても音が変わらず、ミュートしたと誤解するおそれがある。入力ピンとブリッジピンは直接つなぐ。
- 受け取ったサンプルは変更せずに渡す。
- 表示名、ファイル名、サービス名、ハードウェアID、提供元はこのプロジェクト独自の名前にする。INFの対象はサンプルと同じWindows 11（22000）以降、x64だけとする。

## 構成

| 場所 | 内容 | ライセンス |
| --- | --- | --- |
| `driver/virtual-mic/` | simpleaudiosampleを元にしたドライバー、命令の定義、C++のテスト | MS-PL |
| `src/HwSoundMix.MicLink/` | 命令の定義、接続、送信の手順 | MIT |
| `src/HwSoundMix.MicSend.Cli/` | テスト音を送るコマンド `hwmicsend` | MIT |
| `tests/HwSoundMix.MicLink.Tests/` | ドライバーの代役を使う単体テスト | MIT |

- C#とC++は定義ファイルを共有せず、この仕様からそれぞれ書く。両方のテストで、構造体の大きさ、各項目の位置、命令の値を固定する。
- 待ち行列と入力の検査は、WDKに依存しないC++として分ける。GitHub Actionsで、ドライバーを導入せずに通常のプログラムとしてテストする。
- 取り込みは[守る条件](m0-driver-source.md#取り込むときに守る条件)に従う。最初のコミットは未変更のコピーとし、変更は後のコミットに分ける。
- C#は `net10.0` とし、WindowsとLinuxの両方でビルドとテストができること。実際の接続はWindowsだけで行う。

### コマンド

```text
hwmicsend [--mic 1|2] [--delay <秒>] [--wait <秒>] [--repeat <回数>] [--json]
```

- `hwtone generate` と同じ144,000サンプルを、生成ライブラリから直接送る。
- `--mic` は送り先の番号（1または2）。省略時は1。指定したマイクがない場合も、もう一方には送らない。
- `--delay` は録音開始から送り始めるまで。0〜60、既定は3。
- `--wait` は録音開始を待つ上限。1〜600、既定は60。
- `--repeat` は1〜100、既定は1。異常終了の試験で、止める時間を確保するために使う。間の1秒は、48,000フレームの0を音と同じように送る。
- `--json` は次の形式で標準出力に1つだけ書く。成功なら `error` は `null`。数が分からないときは0とする。

```json
{
  "schema": 1, "result": "error", "error": "OVERRUN",
  "sentFrames": 144000, "silenceFrames": 0, "overrunFrames": 480,
  "overrun": {
    "events": 1, "maxEventFrames": 480, "maxBurstFrames": 480,
    "firstMs": 30, "lastMs": 30, "startedUtc": "2027-01-01T00:00:00Z",
    "truncated": false,
    "items": [
      { "atMs": 30, "frames": 480, "pollGapMs": 10, "progressFrames": 480, "operation": "status" }
    ]
  }
}
```

`result` は `ok` か `error`。`sentFrames` はドライバーが受け取った数、`silenceFrames` は、手順5の基準から最後のフレームが受け取られるまでの増加量、`overrunFrames` は、同じ基準から最後の正常応答までの増加量。

版1の既存項目を保ち、引数エラーも含めて末尾に `overrun` を追加する。

- 最初の `acceptedFrames > 0` の応答が起点。対応するUTCが `startedUtc`（未受理なら `null`）。`atMs` は起点からの単調時計による経過ミリ秒。`firstMs` と `lastMs` は最初と最後の増加の観測時刻で、0件なら両方 `null`。
- `events` は前回正常応答から増加した観測回数。`frames` は増加量、`maxEventFrames` はその最大値。`maxBurstFrames` は任意の100 ms窓 `(t−100, t]` の最大合計。0、90、180 msに各480なら960。0件なら最大値も0。
- `items` は先頭64件。65件目から `truncated=true` にし、総量・件数・両最大値・最終時刻は更新し続ける。`operation` は観測した応答の `status` または `write`。`pollGapMs` は増加しなかった応答も含めた直前の正常応答からの時間差、`progressFrames` は同区間の消費増分と補った無音の増分の和。直後の書き込みでは時間差0もある。
- 観測1件に複数の飛びが含まれ得る。進行量はOSが実際に読み取った量を示さない。通常間隔で進行中なら読み取り遅れ、長い間隔なら送信側やVMの停止、停滞後の急進なら位置更新の遅れなどが候補になる。確定にはETW等の別の観測が必要。

| 終了コード | 場面 | `error` |
| ---: | --- | --- |
| 0 | 送信完了 | `null` |
| 1 | `CONNECT` 成功より後の失敗 | `WAIT_TIMEOUT`、`INTERRUPTED`、`UNDERRUN`、`OVERRUN`、`STALLED`（送信中の停滞）、`DRAIN_TIMEOUT`、`DEVICE_LOST`（1617）、`PROTOCOL`（不正な応答）、`CANCELED`（Ctrl+C）、`IO_ERROR` |
| 2 | 引数の誤り | `USAGE` |
| 3 | 開くとき、または `CONNECT` の失敗 | `NO_DEVICE`（2、1617、Windows以外）、`IN_USE`（32）、`ACCESS_DENIED`（5）、`VERSION`（1306、50）、`PROTOCOL`、`CANCELED`、`IO_ERROR` |

## 確認条件

### 導入せずに確認するもの

| # | 対象 | 条件 | 期待する結果 |
| ---: | --- | --- | --- |
| 1 | C++、C# | 構造体の大きさ、項目の位置、命令の値 | 仕様と一致 |
| 2 | C++ | 検査の表の各行。境界の前後の値を含む | 表のとおり。待ち行列は変わらない |
| 3 | C++ | 終端をまたぐ書き込みと読み出し | 順序と値が一致 |
| 4 | C++ | 空きより多い書き込み | 空きの分だけ受け取り、既存の音を上書きしない |
| 5 | C++ | 残りより多い読み出し | 不足分がすべて0。次の読み出しで古い音が出ない |
| 6 | C++ | 録音停止、再開。その後、前の番号を付けて書き込む | 停止前の音が出ない。`captureGeneration` が1増える。前の番号の書き込みは0フレームの受理 |
| 7 | C++ | 録音していないときの書き込み | `acceptedFrames` が0 |
| 8 | C++ | 切断、再接続。その後、前の持ち主の書き込みとクリーンアップが届く | 切断前の音が出ない。数値が0に戻る。新しい接続は影響を受けない |
| 9 | C++ | 区間の途中でPAUSEかSTOPにして再開。通知が1区間、ちょうど1周、1周より長く遅れる。複数回の更新に分かれて追い越す。最初の `WRITE` の前に遅れる。RUNを続けて2回要求する | 前の録音の音が残らない。完了した区間の数と書き終えた量が一致し、数え始めた後に飛ばした区間だけが `overrunFrames` に入る。2回目のRUNで番号と待ち行列が変わらない |
| 10 | C# | 代役が一部だけ受け取る | 欠落も重複もなく144,000サンプルが届く |
| 11 | C# | 代役の消費が一時的に遅い、または速い | 遅い場合は完了、不足した場合は `UNDERRUN`。1秒間止まった場合は `STALLED` |
| 12 | C# | 録音が始まらない、途中で止まる、途中で再開する、最後の書き込みの後で止まる | `WAIT_TIMEOUT`、残りはすべて `INTERRUPTED` |
| 13 | C# | 接続できない、使用中、途中で取り外し、停止前のハンドル、不正な応答 | 対応するエラーと終了コード |
| 14 | C# | 届いた音をWAVの判定処理へ渡す | 合格 |
| 15 | ドライバー | DebugとReleaseのx64ビルド | 警告とエラーなし。INFの検査に合格 |

### 検証環境で確認するもの

[#11](https://github.com/harmowood/hw-sound-mix-transfer/issues/11)で手順にし、[#12](https://github.com/harmowood/hw-sound-mix-transfer/issues/12)で実施する。[#6](https://github.com/harmowood/hw-sound-mix-transfer/issues/6)の環境ができるまで行わない。

| # | 条件 | 期待する結果 |
| ---: | --- | --- |
| 16 | 録音中に `hwmicsend` を1回実行し、終了後に3秒以上録音 | `hwtone analyze --min-tail 2.5` が合格 |
| 17 | 送信せずに録音 | 全サンプルが0 |
| 18 | 送信中にプロセスを強制終了 | 無音になり、古い音が出ない。録音は続く |
| 19 | 強制終了の直後に、録音を新しく始めて再実行 | 接続でき、新しい録音が16に合格 |
| 20 | 2つ目の `hwmicsend` を同時に実行 | 2つ目は `IN_USE`。1つ目は影響を受けない |
| 21 | ほかに録音するアプリがない状態で、送信中に録音を停止し、再び録音 | 送信側は `INTERRUPTED`。新しい録音に前の音がない |
| 22 | 送信中にデバイスを無効化、または削除 | 送信側は `DEVICE_LOST` か `INTERRUPTED`。OSは停止しない |
| 23 | 制御デバイスへ、仕様外の種類の要求と乱数の入力を送る | 仕様に反する要求はすべてエラーで返る。OSは停止しない |
| 24 | 標準設定のDriver Verifierを有効にして16〜23を実施 | 違反の報告がない |
| 25 | OS再起動、スリープからの復帰 | 録音デバイスが戻り、16に合格 |
| 26 | ドライバー削除 | 録音デバイスの一覧が導入前と一致し、元の機器で録音できる |

## 範囲外

複数の仮想マイク（[2本目の設計](m2-second-virtual-mic.md)）、ステレオ、ほかの形式、自動の再接続、遅延の短縮、ARM64、一般配布向けの署名。

## 未確認事項

- 実機と仮想マシンでの動作すべて。
- 100 msの補充で音切れを防げるか。
- 音量のノードを外したときの、Windowsの音量操作の動き。
- RAWだけの構成で、主な通話アプリが録音できるか。
- 古いハンドルを開いたままの停止、再開、削除、再導入の動き。
- `GetReadPacket` を使わない録音側での欠落。`overrunFrames` には入らないため、`hwtone` の判定で確かめる。
- portclsが実際に設定する `FastIoDispatch` の内容。

## 出典

確認日は2026-12-27。

- simpleaudiosample（コミット bc62075）：[ストリーム処理](https://github.com/microsoft/Windows-driver-samples/blob/bc620750290b6bd463a8168ade5e54255ab9cac7/audio/simpleaudiosample/Source/Main/minwavertstream.cpp)、[初期化とPnP](https://github.com/microsoft/Windows-driver-samples/blob/bc620750290b6bd463a8168ade5e54255ab9cac7/audio/simpleaudiosample/Source/Main/adapter.cpp)、[マイクの形式](https://github.com/microsoft/Windows-driver-samples/blob/bc620750290b6bd463a8168ade5e54255ab9cac7/audio/simpleaudiosample/Source/Filters/micarraywavtable.h)、[音量とミュート](https://github.com/microsoft/Windows-driver-samples/blob/bc620750290b6bd463a8168ade5e54255ab9cac7/audio/simpleaudiosample/Source/Filters/micarray1toptable.h)
- [IoCreateDeviceSecure](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/wdmsec/nf-wdmsec-wdmlibiocreatedevicesecure)と、[使えるSDDL](https://learn.microsoft.com/en-us/windows-hardware/drivers/kernel/sddl-for-device-objects)
- [信号処理モード](https://learn.microsoft.com/en-us/windows-hardware/drivers/audio/audio-signal-processing-modes)：RAWかDefaultの少なくとも一方が必要
- [IoDeleteDevice](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/wdm/nf-wdm-iodeletedevice)、[DispatchCleanup](https://learn.microsoft.com/en-us/windows-hardware/drivers/kernel/dispatchcleanup-routines)、[GetReadPacket](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/portcls/nf-portcls-iminiportwavertinputstream-getreadpacket)：Codexのレビューで参照
