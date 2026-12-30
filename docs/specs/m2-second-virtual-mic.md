# M2　2本目の仮想マイク

[開発計画](../development-plan.md) · [受け渡し仕様](m1-mic-interface.md) · [モニター出力と仮想マイクへの出力](m3-output.md) · [導入と復元](../../driver/virtual-mic/INSTALL.md) · [Issue #58](https://github.com/harmowood/hw-sound-mix-transfer/issues/58) · 2026-12-31 設計案 第2版（初版 `f6b6d7f`、基準 `6befd9f`）

**状態**　設計のみ。未実装、実機未確認。1本ごとの形式、命令、検査、待ち行列の動作は[M1の受け渡し仕様](m1-mic-interface.md)（版1）のまま変えない。

## 決定の要約

| 項目 | 1本目 | 2本目 |
| --- | --- | --- |
| 表示名（Windowsとアプリで共通） | `HW Mix Mic 1` | `HW Mix Mic 2` |
| ハードウェアID | `ROOT\HwSoundMixVirtualMic`（変更なし） | `ROOT\HwSoundMixVirtualMic2` |
| 制御デバイス | `\Device\HwSoundMixMic1`（変更なし） | `\Device\HwSoundMixMic2` |
| 送信側が開く名前 | `\\.\HwSoundMixMic1`（変更なし） | `\\.\HwSoundMixMic2` |
| アプリとプリセットのID | `HwSoundMixMic1`（変更なし） | `HwSoundMixMic2` |

- **構成**　ドライバー（`.sys`）、INF、サービスは1つ。Windows上のデバイスは1本ごとに分け、2つ作る。
- **対応**　何番のマイクかは、ハードウェアIDだけで決める。導入や起動の順番では決めない。
- **分離**　音と接続の状態を、ドライバー内の「枠」に1本ずつ持つ。枠どうしで共有する音声データとロックはない。
- **本数**　2本目の導入は任意。1本だけでも、これまでどおり使える。

## 構成の比較

| 観点 | A：デバイス1つに録音端点2つ | **B：デバイス2つ、ドライバー1つ（採用）** | C：ドライバーごと2つに複製 |
| --- | --- | --- | --- |
| 片方だけの無効化・削除 | できない。両方が同時に止まる | できる | できる |
| 片方の録音中に、もう片方を無効化 | 全体が再起動待ちになるおそれ | 対象のデバイスだけで済む見込み（要確認） | Bと同じ |
| 既存コードの制約 | `ownerFdo` は1つのままでよい | `ownerFdo` と `m_AdapterInstances` の「1つだけ」を、枠ごとに直す | 変更は少ないが、名前とソースが二重になる |
| 署名とパッケージ | 1つ | 1つ | 2つ。版のずれも管理する |
| 5本への拡張（[#17](https://github.com/harmowood/hw-sound-mix-transfer/issues/17)） | 5本が一緒に止まる。1本の追加でも全体を入れ直す | 枠、ID、INFの節を1組ずつ足す。必要な本数だけ導入できる | 5つの複製が必要 |

**Bにする理由**　Issue #58は、片方の無効化や削除がもう片方に影響しないことを求める。Windowsが無効化・削除する単位はデバイスなので、Aでは満たせない。Cとの差はドライバー更新の独立だけで、OSの停止はCでも両方に及ぶ。

同じハードウェアIDのデバイスを2つ作る方法は採らない。どちらが1番かが開始順で決まり、再起動や片方の無効化で入れ替わると、別の相手に音を送ってしまう。

## 識別

### 表示名

WinMM（`waveIn`）で録音するアプリには、名前の先頭31文字しか届かない（`szPname` は終端を含めて32文字）。Windowsは端点名を「種類 (デバイス名)」の形にするため、番号を後ろに置くと消える。

| 英語版Windowsでの端点名 | 番号の位置 | 31文字以内か |
| --- | ---: | --- |
| `Microphone (HW Sound Mix Virtual Microphone 2)` | 45 | いいえ。`Microphone (HW Sound Mix Virtua` となり、1本目と同じ |
| `Microphone (HW Sound Mix Mic 2)` | 30 | はい。ただし、`2- ` が付くと33で消える |
| `Microphone (HW Mix Mic 2)` | 24 | はい。`2- ` が付いても27で残る |

- `2- ` は、似た名前の機器があるときにWindowsがデバイス名の前へ付けることがある番号。仮想マイクの番号とは関係がない。
- 日本語版の「マイク (HW Mix Mic 2)」は、さらに短い。
- 1本目も `HW Mix Mic 1` に変える。今の名前のままでは、番号がなく1本目と分からない。IDは変えないので、アプリのプリセットはそのまま使える。
- 端点名がINFのどの文字列から作られるかは実測で決める。デバイスの説明、`Drivers\wave` と `Drivers\mixer` の `Description`、WaveとTopologyの `FriendlyName` を、すべて同じ番号付きの名前にそろえる。
- 利用者は、Windowsの設定で端点名を変えられる。名前は表示と試験だけに使い、送り先の判定には使わない。

### エンドポイントID

Windowsがデバイスの導入時に作る。2本は別々の値になり、再起動しても変わらないが、入れ直しや更新で変わる [1]。値を固定したり、コードや記録に書いたりしない。

- アプリは、今までどおり制御デバイスの名前で送り先を決める。エンドポイントIDは使わない。
- 録音側のアプリ（通話アプリなど）では、入れ直した後に利用者がマイクを選び直す。

### ハードウェアIDから枠を決める

1. `StartDevice` の最初に、`PcGetPhysicalDeviceObject` でPDOを得て、`IoGetDeviceProperty(DevicePropertyHardwareID)` で一覧（`REG_MULTI_SZ`）を読む。大きさを調べてから確保したバッファーは、成功、失敗のどの経路でも解放する。
2. 先頭の文字列の**全体**を、大文字と小文字を区別せずに上の表と比べる。1本目のIDは2本目のIDの先頭部分と同じなので、前方一致にしない。
3. 一致しない場合、読めない場合、長さが0か奇数バイトの場合、先頭の文字列のNUL終端が範囲内にない場合は、`STATUS_DEVICE_CONFIGURATION_ERROR` で開始を失敗にする。1本目とみなさない。
4. 同じ番号の別のデバイスがすでに枠を使っていれば、`STATUS_DEVICE_BUSY` で開始を失敗にする。使用中の枠には触れない。判定は[枠の占有](#枠の占有)に従う。

照合と、手順3の長さ・終端の検査は、WDKに依存しない関数として `core/` に置き、導入せずにテストする。関数にはバイト数を渡し、範囲の外を読まない。レジストリに番号を書く方法は、値の欠落や書き換えでINFと食い違うため使わない。

### 枠の占有

`IRP_MN_STOP_DEVICE` と `IRP_MN_SURPRISE_REMOVAL` の後、`IRP_MN_REMOVE_DEVICE` が届くまでは、`ownerFdo` に元のデバイス（FDO）が残り、`adapterInstances` は0になりうる。どちらか一方だけでは占有を判定できないため、3か所で確かめる。

| 時点 | 確かめること | 防ぐもの |
| --- | --- | --- |
| `StartDevice` の最初。枠を決めた直後で、`NewAdapterCommon` より前 | `lifecycle` を取り、`ownerFdo != nullptr && ownerFdo != DeviceObject` なら `STATUS_DEVICE_BUSY`。確認後に `lifecycle` を放す | 停止中や取り外し中の枠への二重導入が、サブデバイスの登録まで進むこと |
| `NewAdapterCommon` | `InterlockedCompareExchange(&slot->adapterInstances, 1, 0)` が0以外なら `STATUS_DEVICE_BUSY` | 2つのデバイスの同時開始 |
| `StartControl` | `lifecycle` を取ったまま `ownerFdo` をもう一度確かめ、空か自分なら `ownerFdo` を設定する | 最初の確認の後に、別のデバイスが開始や停止をした場合 |

- 停止後の再開では `ownerFdo == DeviceObject` になる。これは許可し、残した制御デバイスを使う。
- `ownerFdo` を空にするのは `IRP_MN_REMOVE_DEVICE` のときだけ。後の確認で失敗したら、自分が登録したものと自分が確保した数だけを戻す。`ownerFdo` と、相手の数は変えない。

## 音の分離

### 枠が持つもの

`Control.cpp` の全体変数を、次の構造体2つの固定配列に置き換える。ページングされない領域に置き、ドライバーの読み込み中は解放しない。

```cpp
struct MicSlot {
    KSPIN_LOCK queueLock;        // このmicrophoneだけを守る
    Microphone microphone;       // 待ち行列、接続枠、録音の番号、epoch、累計
    KMUTEX lifecycle;            // PASSIVE_LEVELだけ
    PDEVICE_OBJECT ownerFdo;
    PDEVICE_OBJECT control;
    LONG adapterInstances;       // m_AdapterInstancesの代わり
    // 固定の表：ハードウェアID、\Device名、\DosDevices名
};
```

| 対象 | 分け方 |
| --- | --- |
| 待ち行列（9,600フレーム）、接続枠、録音の番号、累計 | `Microphone` のインスタンスごと。クラス自体は変えない |
| 排他ロック | 枠ごとの `queueLock`。片方の処理が、もう片方の録音を待たせない |
| 通知タイマー、位置のロック、DMAリング、通知先の一覧 | 今と同じく録音ストリームごと。ストリームが開始時に決めた枠だけを参照する |
| 制御デバイス | 枠ごとに1つ。`IoCreateDeviceSecure` のクラスGUID、権限、`DeviceType` は共通 |
| フィルターの定義表（`minipairs.h` など） | 読み取り専用として共有する。書き換える処理がないことを実装時に確かめる |

### 要求を枠へ届ける

**送信側**　制御デバイスのデバイス拡張に枠へのポインターを入れ、シンボリックリンクを作る前に設定する。`Dispatch` は、宛先の `DEVICE_OBJECT` の拡張だけから枠を決める。

- 全枠の `control` と比べて探す方法は使わない。削除待ちの古い制御デバイスに届くクリーンアップで、枠が分からなくなる。
- 枠を決めた後は、今と同じく `device == slot->control` と `epoch` を確かめる。`epoch` は枠ごとに1から始まり、同じ値になりうる。枠を決める前に `epoch` や `FILE_OBJECT` で持ち主を判定しない。
- デバイス拡張か枠へのポインターが `NULL` なら、ロックを取らず、`STATUS_INVALID_DEVICE_REQUEST` で要求を完了させる。正しい作成手順では起きないが、OSの停止を防ぐために確かめる。

**録音側**　`StartDevice` が決めた枠を、`InstallAllCaptureFilters` から `InstallEndpointFilters` の `DeviceContext`（今は `NULL`）に渡す。`CMiniportWaveRT::m_DeviceContext` まではすでに届く。

- `CreateMiniportWaveRTSimpleAudioSample` は、`DeviceContext` が `NULL` なら失敗を返す。
- ストリームは `Init` の**最初**に枠を設定する。`Init` が失敗しても、デストラクターが `ReleaseBuffer` から `ChangeState(KSSTATE_STOP)` を呼び、`queueLock` を取るため。枠がない場合の `ChangeState` は、ロックを取らずに戻る。
- `minwavertstream.cpp` の `hwmic::microphone` と `hwmic::queueLock` を、すべて自分の枠に替える。全体変数の宣言を消し、替え漏れをビルドエラーにする。

**ロックの順序**　「位置、待ち行列」の順は変えない。2つの枠の `queueLock` や `lifecycle` を同時に持たない。

### アプリ側

- `HwSoundMix.MicLink` に `MicPort`（`Mic1`、`Mic2`）を設け、固定のパスへ対応させる。保存値や利用者の入力をパスに連結しない。
- `MicDevice`、`MicLinkClient`、`MicSender` の、送り先を指定しない生成方法をなくす。指定を忘れて1本目へ送る誤りを、ビルドで防ぐ。
- `DestinationValidator` に、ID、対応先、表示名、`MicPort` の表を1つ置く。`VirtualMicOutput` は、選ばれたIDの行だけを照会して開く。使えないときに、もう片方を試さない。
- `VirtualMicOutput` のコンストラクターは、未知の `deviceId` でも例外を出さない。今と同じく `ValidateOpenTarget` で `InvalidTarget` として失敗させる。既定の `MicLinkClient(port)` は、`ValidateOpenTarget` が解決した `MicPort` だけを使い、検証に成功した後で作る。
- `hwmicsend` は、`--mic` を含む引数の検査が済んでから `MicSender(port)` を作る。引数の誤りでは作らない。テスト用の差し替え口は残す。
- `GetVirtualMics` は2つの名前を別々に照会する。片方の照会に失敗しても、使えるもう片方を返す。1件も使えないときは、1つでも失敗か対応先の不一致があれば今の例外、すべて「名前なし」なら0件とする。
- 送り先ごとの `VirtualMicOutput`、待ち行列、スレッド、許可は、[今の設計](m3-output.md)のまま列ごとに持つ。

## 障害の独立性

| 出来事（2本目で起きた場合。逆も同じ） | 2本目 | 1本目 |
| --- | --- | --- |
| 送信側の切断、異常終了、強制終了 | クリーンアップで待ち行列を空にし、接続枠を空ける | 変化なし |
| 録音の停止、録音アプリの強制終了 | 録音の番号が変わる。送信側は `INTERRUPTED` | 変化なし |
| 列の停止、送信の失敗 | その列だけ `Failed` か `Lost` | 送信を続ける |
| 無効化（録音なし） | 送信側は `DEVICE_LOST`。制御名と端点が消える | 変化なし |
| 無効化・削除（録音中） | 再起動待ち（3010）になりうる。それまで動く | 再起動待ちにならず、続く見込み（要確認） |
| 開始の失敗、同じIDの二重導入 | そのデバイスだけ問題コードが付く | 変化なし |
| 古いハンドルが残ったままの削除と再導入 | 2本目の開始だけ失敗する | 変化なし |

実装で守ること：

- `StopControl` は、`ownerFdo` が一致する枠だけを止める。枠は配列から探す。突然の取り外しでは `m_pCommon` が先に解放されるため、そこから枠をたどらない。一致する枠がなければ何もしない。
- `NewAdapterCommon` に枠を渡し、数の確保と解放をその枠だけで行う（[枠の占有](#枠の占有)）。デストラクターの `ASSERT(m_AdapterInstances == 0)` も枠ごとにする。確保に失敗した経路で、使用中の数を減らさない。
- `InstallDispatch` は、枠のロックをすべて初期化してから `MajorFunction` を差し替える。`RestoreDispatch` は今と同じく `DriverUnload` で1回だけ行う。片方の削除では、もう片方がドライバーを使っているため呼ばれない。

**独立しないもの**　OSの停止、再起動とスリープ、Windowsの音声サービスの再起動、ドライバーの更新、パッケージの削除は、両方に及ぶ。アプリの［送信を停止］と［すべて停止］も、今までどおり両方を止める。

## 導入、切り替え、削除

対象は、本人が了承した、復元できる検証環境だけ。普段使うPCでは行わない。証明書、テスト署名、スナップショットの手順は[INSTALL.md](../../driver/virtual-mic/INSTALL.md)に従い、実装のPRで下の内容を反映する。

### 1本だけの環境から切り替える

端点名は古い名前が残ることがあるため、上書き更新はせず、入れ直す。

1. 送信・録音アプリを閉じ、スナップショットを作る。デバイスのインスタンスID、公開名（`oem番号.inf`）、録音機器の一覧を控える。
2. 1本目のデバイスを `pnputil /remove-device` で削除し、古いパッケージを `pnputil /delete-driver` で削除する。再起動待ちなら、再起動してから進む。
3. 新しいパッケージのフォルダーで、次を**1回ずつ**実行する。

   ```powershell
   devcon.exe install .\HwSoundMixVirtualMic.inf 'ROOT\HwSoundMixVirtualMic'
   devcon.exe install .\HwSoundMixVirtualMic.inf 'ROOT\HwSoundMixVirtualMic2'
   ```

4. デバイスが2つとも正常で、録音機器に `HW Mix Mic 1` と `HW Mix Mic 2` が1つずつあることを確かめる。通話アプリなどでマイクを選び直す。

INFの `DriverVer` と、`.sys` の版（`HwSoundMixVirtualMic.rc`）は、どちらも `1.1.0.0` に上げる。インスタンスIDは `ROOT\MEDIA\0000` のような連番になるため、番号の判別には使わず、ハードウェアIDの完全一致で対象を特定する。

### 削除と戻し方

- **2本目だけやめる**　2本目のインスタンスIDを確かめ、`pnputil /remove-device` だけを実行する。パッケージは消さない。`/delete-driver /uninstall` は1本目も止める。
- **すべて削除する**　2つのデバイスを1つずつ削除し、両方が消えたことを確かめてから、パッケージを1回だけ削除する。
- **1本だけの版に戻す**　すべて削除してから、古いパッケージを1本目のIDで1回だけ導入する。緊急時はスナップショットへ戻す。

### 新旧の組み合わせ

| アプリ | ドライバー | 動作 |
| --- | --- | --- |
| 新 | 旧（1本） | 1本目だけが候補に出る。Windows側の表示名は古いまま |
| 旧 | 新（2本） | 1本目だけを使える |

2本目を保存したプリセットを、2本目のない環境で開いた場合は未割り当てにする。1本目へ割り当て直さない。

## 変更範囲

| 場所 | 変更 |
| --- | --- |
| `driver/virtual-mic/core/` | ハードウェアIDの照合をヘッダーだけの新しいファイルで追加（ビルドの定義を変えずに済む）。`Microphone` と `Capture` は変えない |
| `Source/Main/Control.h`、`Control.cpp` | 枠の配列、デバイス拡張、枠ごとの開始と停止 |
| `Source/Main/adapter.cpp`、`common.cpp`、`Source/Inc/common.h` | 枠の決定、`DeviceContext` の受け渡し、アダプター数の管理 |
| `Source/Main/minwavert.cpp`、`minwavertstream.h`、`minwavertstream.cpp` | `NULL` の検査、枠の保持と参照 |
| `Source/Main/HwSoundMixVirtualMic.inx` | 2本目のモデルと導入の節、番号付きの名前、`DriverVer`。サービスとファイルは共通 |
| `Source/Main/HwSoundMixVirtualMic.rc` | `FILEVERSION` と `PRODUCTVERSION` を `1,1,0,0`、`FileVersion` と `ProductVersion` を `1.1.0.0` にする |
| `driver/virtual-mic/tests/CoreTests.cpp`、`INSTALL.md` | 2本分のテスト、上の手順 |
| `src/HwSoundMix.MicLink/` | `MicPort` と、送り先の指定。`MicProtocol.cs` は変えない |
| `src/HwSoundMix.MicSend.Cli/` | `--mic 1` か `--mic 2`。省略時は1。ほかの値は `USAGE`。JSONの形は変えない |
| `src/HwSoundMix.App.Core/` | `DestinationCatalogSupport.cs` の表と一覧、`VirtualMicOutput.cs` の照会と接続 |
| `tests/driver-install/Probe/`（`hwprobe`） | 最後に省略できる引数 `1` か `2` を追加。省略時は1 |
| `tests/driver-install/Test-DriverInstall.ps1`、`.github/workflows/driver-install.yml` | 2つのハードウェアIDの導入、下の条件8〜17。未変更のサンプルを試す経路は残す |
| 既存のC#テスト | 新しい生成方法と、2本目の追加に合わせる |

**触らないもの**　`minipairs.h`、`mictoptable.h`、`micwavtable.h`、`FastIo.cpp`（`DeviceType` で判定しており、2つ目にもそのまま使える）、`tests/driver-install/Recorder/`（`hwrec`。名前で選べる）、`WindowsOutputRuntime.cs`、`WindowsDosDeviceQuery.cs`、`HwSoundMix.Engine`、`HwSoundMix.Mixing`、`HwSoundMix.Capture`、WPFの画面。変更が必要と分かったら、理由をIssueに書いてから広げる。

`Test-DriverInstall.ps1` の注意：

- 「新しく現れた最初の録音デバイス」を選ぶ今の方法をやめ、`HW Mix Mic 1` と `HW Mix Mic 2` を名前に含む端点を、それぞれちょうど1件選ぶ。31文字に切られた後の名前で確かめることになる。
- `hwrec` は、一覧を調べた後に番号でデバイスを開く。導入や無効化の途中で録音を始めると別の機器を開きうるため、一覧が落ち着いてから始める。
- 書き換えた試験スクリプトは、実行前に別の会社のAIの静的レビューを受ける（[AGENTS.md](../../AGENTS.md)）。

### 分け方

次の順に、3つのPRに分ける。

1. **送信の道具**　`MicLink`、`hwmicsend --mic`、`hwprobe` の引数。App.Coreは1本目を明示する変更だけ。
2. **ドライバー**　`driver/`、導入試験、`INSTALL.md`。CIで条件1〜3と8〜17を確かめる。
3. **アプリ**　候補の一覧と `VirtualMicOutput`。

## 確認条件

### 導入せずに確認するもの

| # | 対象 | 条件 | 期待する結果 |
| ---: | --- | --- | --- |
| 1 | C++ | ハードウェアIDの照合。正しい2つ、大文字小文字の違い、`…VirtualMic3`、`…VirtualMic22`、途中で切れた名前、空、奇数バイト、終端なし。範囲の直後に続きの文字を置いた場合を含む | 正しい2つだけが対応する枠になる。ほかはすべて失敗 |
| 2 | C++ | 2つの `Microphone` と `Capture` に別々の値を交互に書き、交互に読む。容量の境界と、待ち行列の終端をまたぐ場合を含む | 互いの値が1つも現れない。残量、番号、累計も影響しない |
| 3 | C++ | 片方だけを切断、録音停止、取り外し、再開。両方の `epoch` が同じ値の場合を含む | もう片方の残量、番号、累計、接続が変わらない |
| 4 | C# | `MicPort` と、CLIと `hwprobe` の引数 | 指定した固定パスだけを開く。省略時は1本目、範囲外は開かずに失敗。未知の `deviceId` の `VirtualMicOutput` は作成でき、開始後に `InvalidTarget` となり、接続部品を1つも作らない |
| 5 | C# | 2本のうち、名前なし、照会失敗、対応先の不一致、対応先が互いに入れ替わった場合の組み合わせ | 正しいものだけが候補に出る。もう片方を代わりに開かない |
| 6 | C# | 2列に別々の音を同時に送り、片方を失敗、喪失、停止、応答停止にする | 音が混ざらない。もう片方の送信と許可が続く |
| 7 | C# | 1本目のIDを保存した既存のプリセットと、2本目がない環境の2本目のプリセット | 前者は1本目に一致。後者は未割り当て |

### CIと検証環境で確認するもの

GitHub Actionsの `Driver install check` をDebugとReleaseで行い、その後に本人の了承を得た仮想マシンで行う。条件9〜13は、1本目と2本目を入れ替えて2回ずつ行う。

CIは再起動できない。録音中の無効化は再起動待ち（3010）になりうるため、1回の実行を次の順に固定し、最後に置く。

1. 1本目、2本目の順に導入し、条件8〜15を行う。
2. すべて削除し、条件16の「削除」を判定する。
3. **2本目、1本目の順**に再導入し、条件8を逆順で確かめる。Driver Verifierを有効にして条件9〜13を行う。
4. すべて削除し、条件16の「Verifier付きの削除」を判定する。
5. もう一度導入し、Driver Verifierを有効にし直して、条件17を行う。その後は後始末だけにする。

| # | 条件 | 期待する結果 |
| ---: | --- | --- |
| 8 | 2本を導入。同じ実行の中の再導入（上の手順3）では、2本目を先に導入 | 端点が2つ増え、WinMMの名前に `Mic 1` と `Mic 2` が残る。順番を変えても、名前と制御デバイスの対応が同じ |
| 9 | 片方だけに送り、両方を同時に録音 | 送った側は `hwtone analyze` に合格。**もう片方は全サンプルが0** |
| 10 | 両方へ1秒ずらして同時に送り（`--delay 3` と `--delay 4`）、両方を録音 | 両方が144,000フレーム、不足とあふれ0、`hwtone analyze --min-tail 2.5` に合格 |
| 11 | 両方へ送信中に、片方の送信プログラムを強制終了し、すぐに再接続 | 終了した側は[M1の条件18・19](m1-mic-interface.md#検証環境で確認するもの)に合格。もう片方は最後まで不足とあふれ0 |
| 12 | 両方を録音中に、片方の録音だけを停止して再開 | 止めた側の送信は `INTERRUPTED` で、新しい録音に前の音がない。もう片方は続く |
| 13 | 片方で送信と録音を続け、録音していないもう片方を無効化、有効化、削除、再導入 | `pnputil` が0。送信待ちだった側は `DEVICE_LOST`。続けた側は不足とあふれ0で、録音の長さも欠けない。戻した側は条件9に合格 |
| 14 | 同じハードウェアIDのデバイスを、もう1つ作る | 追加したデバイスだけが開始に失敗。既存の2本は条件10に合格。追加分の削除後も同じ |
| 15 | `hwprobe` を片方に行いながら、もう片方で送信と録音。両方に同時の約100秒の送信も行う | `hwprobe` の不一致は0件。もう片方と、約100秒の送信は不足とあふれ0 |
| 16 | 録音も再起動待ちもない状態で、すべて削除する。Driver Verifierなし（条件8〜15の後）と、あり（条件8の逆順と9〜13の後）の2回 | `pnputil` がすべて0。端点、デバイス、パッケージが導入前に戻り、ドライバーの読み込みも外れる。違反の報告がない |
| 17 | **最後に行う。** 両方を録音中に、片方を無効化。CIではDebugで2本目、Releaseで1本目を対象にする | 終了コードが0か3010。対象でない側は最後まで続き、問題コードも付かない |
| 18 | 仮想マシンだけ：1本だけの版からの切り替え、OS再起動、スリープ復帰、標準設定のDriver Verifier、1本だけの版への戻し | 番号の対応が変わらない。各段階の後にM1の条件16に合格 |
| 19 | 仮想マシンだけ：アプリの2列に別々の合成音を割り当て、2つの録音アプリで受ける。片方の列だけを停止 | 選んだ音だけが届き、もう片方の列は続く |

- **3010の扱い**　条件17より前に3010が出たら、その条件を不合格とし、続きを行わない。条件17で3010が出た後の後始末は「未判定」と記録し、合格にも不合格にも数えない。ただし、`pnputil` が0と3010以外を返したら不合格にする。クリーンな削除の合否は、条件16の2回で確定している。有効化、削除、再導入の続きは、再起動できる仮想マシンで確かめる。
- **条件10でずらす理由**　`hwmicsend` は、どちらにも同じテスト音を送る。同時に始めると、混ざっても区別できない。1秒ずらせば、片方の音がもう片方の無音区間に重なり、混入は `NOISE` になる。`--delay` はそれぞれの録音開始から数えるため、2つの録音の開始時刻の差を記録し、0.5秒を超えたらやり直す。混ぜたWAVを `hwtone` が不合格にすることも、先に単体テストで確かめる。
- **判定の主役は条件9**　「全サンプル0」で混入ゼロを示す。`hwrec` は32ビット浮動小数点で受け取るため、16ビット変換時の±1は入らない。
- **不足とあふれが出た場合**　検証環境の仮想マシンでは、M1でも時計のずれと `OVERRUN (480)` が起きた。1本だけのときの結果を先に測り、2本の結果と分けて記録する。条件を緩めて合格にしない。
- M1の条件16〜23は、1本目と2本目のそれぞれで合格すること。ただし条件22のうち、録音中の無効化は条件17で兼ね、録音中の削除は仮想マシンで行う。

## 3本以上への拡張

枠の配列、ハードウェアIDの表、INFの節、`MicPort`、アプリの表に1行ずつ足す。今回は2本に固定し、本数の設定や動的な追加は作らない。3本以上に進むかは、[5アプリの設計](m4-five-apps.md)のとおり、2本での実測と既存の仮想デバイス案を比べて決める。

## 範囲外

3本以上の導入、一般配布向けの署名、導入用の画面、デバイス名の変更機能、録音アプリでの自動選択、実通話での確認。

## 未確認事項

- 端点名が実際にINFのどの文字列から作られるか。英語版と日本語版で、番号が31文字以内に残るか。種類の部分が長い言語では、番号が消えるおそれがある。その場合は、ピンの名前（`KsPinDescriptor.Name`）に番号を付ける方法 [2] を検討する。
- 片方の録音中に、録音していないもう片方の無効化・削除が、再起動待ちにならずに終わるか。
- 2本の同時録音で、仮想マシンでも不足とあふれが0になるか。
- 片方が再起動待ちの間の、もう片方の無効化や再導入の動き。
- `IRP_MN_STOP_DEVICE` 後の再開と、停止中の二重導入。CIで起こす手段を決めていないため、当面はコードレビューで確かめ、実測済みとは扱わない。

## 出典

確認日は2026-12-31。

1. [Endpoint ID Strings](https://learn.microsoft.com/en-us/windows/win32/coreaudio/endpoint-id-strings)：更新や再導入で変わり、再起動では変わらない。中身を解釈しない
2. [Friendly Names for Audio Endpoint Devices](https://learn.microsoft.com/en-us/windows-hardware/drivers/audio/friendly-names-for-audio-endpoint-devices)：種類の名前の決まり方、利用者による変更
3. [Device Properties](https://learn.microsoft.com/en-us/windows/win32/coreaudio/device-properties)：端点名の形（`Speakers (XYZ Audio Adapter)`）
4. [WAVEINCAPS](https://learn.microsoft.com/en-us/windows/win32/api/mmeapi/ns-mmeapi-waveincaps)：`szPname[MAXPNAMELEN]`。32文字は `hwrec` の定義で確認
5. [IoGetDeviceProperty](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/wdm/nf-wdm-iogetdeviceproperty)：PDOを渡し、PASSIVE_LEVELで呼ぶ
