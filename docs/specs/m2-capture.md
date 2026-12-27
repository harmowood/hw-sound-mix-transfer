# M2 音の取得の設計

[開発計画](../development-plan.md) · [送り先ごとのミックス](m2-mixer.md) · [AIの役割分担](../ai-roles.md) · 版 2（2026-12-27）

**状態**　実装し、確認条件1〜12の単体テストと、Windows 11（ビルド26300）での確認用プログラム（13〜20、合成音のみ）に合格した。実際のマイク、通話アプリ、ブラウザでの確認は未着手。Antigravityのレビュー（重大2件、中4件、軽微3件）の指摘を設計に反映した。[#32](https://github.com/harmowood/hw-sound-mix-transfer/issues/32)

物理マイクと、選んだアプリの再生音を取り込み、[待ち行列](m2-mixer.md#待ち行列)へ渡すWindows向けの部品を決める。仮想マイクのドライバーは使わない。

## 決定の要約

| 項目 | 決定 |
| --- | --- |
| 対応するOS | Windows 11。アプリの音の取得は、ビルド20348未満では使えないと知らせる |
| アプリの音 | WASAPIのプロセス別ループバック。選んだプロセスと、その子孫の音を取り込む |
| マイク | WASAPIの共有モード。利用者が選んだ機器だけを、機器のIDで開く |
| 受け取る形式 | 48,000 Hz、ステレオ、32ビット浮動小数点。変換はWindowsに任せ、モノラルには `SampleConverter` で変える |
| アプリの識別 | プロセスIDと起動時刻の組。名前では探さない |
| 機器やアプリが失われたとき | その取得だけを止めて無音にする。自動では再開しない |
| 音の保存 | しない。ログにも残さない |

## 試作で確かめたこと

2026-12-27、Windows 11 Home（ビルド26300）で、合成した正弦波だけを鳴らし、プロセス別ループバックを確かめた。マイクの形式の変換は公式資料 [4] に基づくもので、実機では確かめていない。試作のコードはリポジトリに入れていない。

| 確かめたこと | 結果 |
| --- | --- |
| 形式 | 48,000 Hzの32ビット浮動小数点（1、2チャンネル）と、44,100 Hzの16ビット（2チャンネル）を開けた。`GetMixFormat` は `E_NOTIMPL` で使えない |
| 2つのプロセスを同時に再生 | 選んだ側は約−18と−15 dBFS、選ばない側は−97 dBFS以下 |
| 子の音 | 親を選ぶと子の音も入る。取得を始めた後に起動した子も入る。親が終了しても、子の音は届き続ける |
| 選んだプロセスの終了後 | エラーにならず、無音が届き続ける。同じ実行ファイルの別プロセスの音は入らない |
| 存在しないプロセスID | エラーにならず、無音が届く |
| 1回に届く量 | 480フレーム |
| 読み出しを50 msと150 ms止めたとき | どちらも、止めるたびに直近の約30 ms（1,440フレーム）しか残らない。200 msのバッファを要求しても同じ |
| 音量 | 再生した値と一致しない。−66 dBFSの音が約−62、−50 dBFSの音が約−37 dBFSで届き、数秒かけて大きくなった。左だけの音が右にも入った |

最後の結果から、ループバックには、再生機器の音響効果がかかった後の音が届くと考えられる。効果を切った状態との比較はしていない。このため、確認では絶対的な音量を合否に使わず、周波数ごとの差で判定する。

公式資料では、必要なビルドの記載が分かれている。サンプルは20348以降 [1]、関数の説明は20438以降 [2]。どちらもWindows 11（22000以降）なら満たす。

## 範囲

含む：機器とアプリの一覧、取得、形式の変換、開始と停止、失われたときの停止、合成音による確認用プログラム。

含まない：画面、仮想マイクへの出力、録音ファイルの保存、全体の緊急停止（[#16](https://github.com/harmowood/hw-sound-mix-transfer/issues/16)）、ブラウザのタブごとの分離。

## 構成

- `src/HwSoundMix.Capture/`（`net10.0`、MIT、追加の依存なし）。`HwSoundMix.Mixing` を参照する。
- `tests/HwSoundMix.Capture.Tests/`（既存と同じ版のMSTest）。WindowsとLinuxの両方で動き、音声機器を使わない。
- `tests/HwSoundMix.Capture.Check/`。Windowsで手動で動かす確認用プログラム。自動テストでは実行しない。

3つとも `HwSoundMix.slnx` に加える。Windowsの関数は、COMとP/Invokeの宣言を自分で書いて呼ぶ。公式サンプルのコードは写さない。

```csharp
public sealed record Microphone(string Id, string Name);
public readonly record struct ProcessKey(int ProcessId, long StartTime);   // StartTime は GetProcessTimes の作成時刻
public sealed record PlayingApp(ProcessKey Key, string Name);

public static class CaptureSources          // 呼ばれたときに調べる。音は開かない
{
    public static bool SupportsApps { get; }             // Windowsのビルド20348以降
    public static IReadOnlyList<Microphone> GetMicrophones();
    public static IReadOnlyList<PlayingApp> GetApps();
}

public enum CaptureState { Stopped, Starting, Running, Lost, Failed }

public readonly record struct CaptureStatus(
    CaptureState State, int ErrorCode, long CapturedFrames, long Discontinuities);

public sealed class AudioCapture : IDisposable
{
    public static AudioCapture ForMicrophone(string id);
    public static AudioCapture ForApp(ProcessKey app);
    public AudioQueue Queue { get; }        // この取得だけが書き込む。合成側は Read と Stats だけを使う
    public CaptureStatus Status { get; }    // どのスレッドからでもよい
    public void Start();
    public void Stop();
    public void Dispose();                  // Stop と同じ。2回呼んでもよい
}
```

Windows以外で一覧、`ForMicrophone`、`ForApp` を呼ぶか、`SupportsApps` が偽のときに `GetApps`、`ForApp` を呼ぶと、`PlatformNotSupportedException` にする。`SupportsApps` は、Windows以外では偽を返す。空のIDと、0以下のプロセスIDは `ArgumentException`、`Dispose` の後の `Start` は `ObjectDisposedException` にする。

## 一覧

画面のスレッド（STA）からも呼べるように、2つの一覧はMTAのスレッドで調べ、終わるまで待って返す。呼び出し元のスレッドのCOMの状態は変えない。

### マイク

使用できる状態（`DEVICE_STATE_ACTIVE`）の録音機器だけを返す。既定の機器に印は付けず、自動で選ばない。

### アプリ

1. 使用できるすべての再生機器の音声セッションを調べ、終了していないセッションのプロセスを集める。システム音、終了済みのプロセス、このアプリ自身とその先祖は除く。`GetProcessId` は、複数のプロセスで使うセッションでは `AUDCLNT_S_NO_SINGLE_PROCESS` を返す。これも成功として扱い、IDが0なら除く。
2. 親が同じ実行ファイル（完全なパスが一致）で、親の起動時刻が子以前なら、親へさかのぼる。このアプリ自身か先祖に達したとき、親の情報を読めないとき、親が終了しているとき、一度たどったプロセスに戻ったときは、その手前で止める。ブラウザのように音を別のプロセスで鳴らすアプリを、1つにまとめるため。
3. 同じ `ProcessKey` を1つにまとめる。

`Name` は実行ファイルの名前にする。ウィンドウの題名は、通話相手の名前などを含むため使わない。情報を読み取れないプロセスは一覧に出さない。

選んだアプリが起動した別のアプリの音も、子孫なら入る。親と子孫の両方を選ぶと、同じ音が2回入る。画面での注意は[#15](https://github.com/harmowood/hw-sound-mix-transfer/issues/15)で扱う。

## 開始と停止

1つの `AudioCapture` が専用のスレッド（MTA）を1本持つ。COMの作成から解放までを、このスレッドで行う。`Start`、`Stop`、`Dispose` は1つの操作用のロックで直列にする。`Status` は別の短いロックで守り、停止を待つ間も読めるようにする。

| 状態 | 意味 |
| --- | --- |
| `Stopped` | 作成直後と、動作中に `Stop` した後 |
| `Starting` | 開いている途中 |
| `Running` | 取り込み中 |
| `Lost` | 開くときか動作中に、対象の機器やアプリがなかった、または失われた |
| `Failed` | 開くときか動作中に、それ以外の理由で続けられなくなった |

- **`Start`**　`Starting` か `Running` なら何もしない。それ以外は、前のスレッドの終了を最大5秒待つ。状態を `Starting`、`Status` の数と `ErrorCode` を0にし、`Queue.Start()` で得た番号を渡して新しいスレッドを始め、すぐに戻る。
- **`Stop`**　最初に `Queue.Stop()` を呼び、すぐに無音にする。次に停止の合図を出し、スレッドの終了を最大5秒待つ。終了を確かめてから、`Starting` か `Running` なら `Stopped` にする。すでに `Lost` か `Failed` なら、理由が分かるように状態と `ErrorCode` を残す。
- **スレッドが自分から終わるとき**　先に `Queue.Stop()` を呼び、次に `Status` のロックの中で `Lost` か `Failed` にする。停止の合図が先に出ていれば、状態を変えない。合図を出す処理も同じロックの中で行い、先に起きた方で決まるようにする。
- **終了を待ちきれないとき**　`Start` と `Stop` は `TimeoutException` にし、状態を `Failed` にする。この `AudioCapture` は再び使えない。以後の `Start` は `InvalidOperationException`、`Stop` と `Dispose` は待たずに戻り、`Failed` を保つ。新しく作り直せば、待ち行列も別になるため、古いスレッドの影響を受けない。
- **`Dispose`**　`Stop` と同じ処理をするが、例外を出さない。その後の `Stop` は何もしない。
- 開く途中で停止の合図が来たら、開くのをやめる。取り込みを始める直前にも合図を確かめる。

### 状態とエラーの対応

`ErrorCode` はWindowsのHRESULT。Windowsの関数がエラーを返さない場合は、下の表の値にする。次の `Start` まで残す。

| 原因 | 時点 | 状態 | `ErrorCode` |
| --- | --- | --- | --- |
| 利用者が停止した | いつでも | `Stopped` | 0 |
| プロセスがない（`OpenProcess` が `ERROR_INVALID_PARAMETER`） | 開くとき | `Lost` | `0x80070057` |
| プロセスが終了した、起動時刻が違う | 開くとき。終了は動作中も | `Lost` | 0 |
| 機器が見つからない（`E_NOTFOUND`） | 開くとき | `Lost` | `0x80070490` |
| 機器が使用できない状態 | 開くとき、動作中 | `Lost` | `0x88890004` |
| `AUDCLNT_E_DEVICE_INVALIDATED` | 開くとき、動作中 | `Lost` | `0x88890004` |
| 権限がない（`E_ACCESSDENIED`） | 開くとき | `Failed` | `0x80070005` |
| 自分自身か先祖、または再生用の機器を指定した | 開くとき | `Failed` | `0x80070057` |
| 開く処理か音の到着を待つ時間、スレッドの終了を待つ時間が切れた | 開くとき、動作中、停止時 | `Failed` | `0x800705B4` |
| そのほかのエラー | 開くとき、動作中 | `Failed` | Windowsが返した値 |

### アプリの音を開く手順

1. プロセスのハンドルを開き、起動時刻が `ProcessKey` と一致するか確かめる。ハンドルは取得が終わるまで閉じない。開いている間は、Windowsが同じプロセスIDを別のプロセスに割り当てないため。
2. 自分自身か、自分の先祖のプロセスなら断る。このアプリの出力を取り込み、音が回るのを防ぐ。先祖は、親の起動時刻が子以前の場合だけたどり、一度たどったプロセスに戻ったら止める。実行ファイルの一致は求めない。
3. `ActivateAudioInterfaceAsync` に `VAD\Process_Loopback` と、対象とその子孫を含める指定を渡す。完了を最大5秒待つ。完了を受け取るオブジェクトは `IAgileObject` を実装する。
4. 共有モードで `LOOPBACK`、`EVENTCALLBACK`、`AUTOCONVERTPCM`、`SRC_DEFAULT_QUALITY` を指定して初期化する。`hnsPeriodicity` は0にする。

この呼び出しは取り消せないため、待つのをやめた後に完了の通知が届くことがある。通知を受け取るオブジェクトは、待つ側がやめたかどうかを短いロックで管理する。やめた後に届いたら、受け取ったCOMのオブジェクトをその場で解放し、待つ側のイベントには触らない。

プロセスが終了しても無音が届き続けるため、終了はプロセスのハンドルで検出し、`Lost` にする。子孫が残っていても止める。

### マイクを開く手順

1. IDで機器を取得する。録音用で、使用できる状態か確かめる。
2. 共有モードで `EVENTCALLBACK`、`AUTOCONVERTPCM`、`SRC_DEFAULT_QUALITY` を指定して初期化する。`hnsPeriodicity` は0にする。

IDで開くため、Windowsの既定の機器が変わっても別の機器へ移らない。

## 取り込み

1. 停止の合図、プロセスの終了、音の到着の順に優先して待つ。2秒間合図がなければ、届いている音の有無を1回調べ、マイクなら機器の状態、アプリならプロセスの終了も確かめる。喪失が分かれば `Lost`、音があれば続け、どちらでもなければ時間切れとする。機器の抜去で合図が来なくなる場合に備えるため。
2. 届いている音を、なくなるまで読む。1回分ごとに停止の合図を確かめる。`GetBuffer` が `AUDCLNT_S_BUFFER_EMPTY` を返したら、`ReleaseBuffer` を呼ばずに終える。
3. 無音の印（`AUDCLNT_BUFFERFLAGS_SILENT`）があれば、渡された領域を読まず、0を書き込む。
4. それ以外は、480フレームずつ `SampleConverter.ToMono` でモノラルにし、`Queue.Write` に渡す。1回の量は480とは限らないものとして扱う。
5. 途切れの印（`AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY`）は、開始後に初めて1フレーム以上受け取った回を除いて数える。音は補わない。

バッファの要求は200 msとする。ループバックでは効果がなく、約30 msを超えて止まると音が失われる。スレッドの優先度を上げるため、`AvSetMmThreadCharacteristics` に `Pro Audio` を指定する。失敗しても続ける。

動作中は、メモリの確保、ファイルや通信の処理、ログ出力、画面の待ち合わせをしない。必要な領域は、取り込みを始める前に確保する。

## テストのための分け方

Windowsの呼び出しは、内部のインターフェース `ICaptureStream` の後ろに置く。開く、始める、待つ、1回分を取る、返す、閉じる、だけを持つ。状態の移り変わり、待ち行列への書き込み、エラーの分類は、その手前で行い、偽の `ICaptureStream` で試す。親をさかのぼる処理も、プロセスの一覧を引数で受け取る内部の関数にする。

## 確認条件

### 自動テスト（WindowsとLinux）

| # | 条件 | 期待する結果 |
| ---: | --- | --- |
| 1 | 作成しただけで `Start` を呼ばない | 何も開かない。`Stopped` で、待ち行列は無音 |
| 2 | 480、441、1、1,500フレームの音と無音の印を混ぜて届ける | 順序と値が保たれ、`CapturedFrames` が一致。無音の印では、領域の中身にかかわらず0 |
| 3 | [状態とエラーの対応](#状態とエラーの対応)の、開くときの各行を起こす | 状態と `ErrorCode` が表と一致し、待ち行列は無音 |
| 4 | 同じ表の、動作中の各行を起こす。2秒間届かない場合は、喪失、音の残り、どちらでもない、の3通り | 状態と `ErrorCode` が一致。その取得だけが止まる。同時に動く別の取得は続く。自動で開き直さない |
| 5 | 停止して別の音で再開する。開く途中と、1回分を処理している途中の停止を含む | 前の音が出ない。`Stop` から戻った後に書き込まれない。`Lost` の後の `Stop` では、状態と `ErrorCode` が残る |
| 6 | 2つのスレッドから `Start` と `Stop` を500回ずつ呼び、別のスレッドで `Status` を読み続ける。喪失と停止を同時に起こす場合を含む | 終わる。最後の状態が、先に起きた方と一致する。同時に開いている数は1以下で、開いた数と閉じた数が一致 |
| 7 | 閉じる処理が終わらない。`Stop` で待つ場合と、`Lost` の後の `Start` で待つ場合 | どちらも約5秒で `TimeoutException`。待ち行列は無音。待つ間も `Status` を読める。その後の `Stop` と `Dispose` はすぐ戻り、`Failed` のまま。再び開始できない |
| 8 | 親をさかのぼる。同じ実行ファイル、別の実行ファイル、親の終了、親のIDの再利用、循環、読めない親、このアプリ自身と先祖を含む。取得で断る先祖の判定も試す | 規則どおり。無関係なプロセスを先祖とみなさない。必ず終わる |
| 9 | 準備の後、取り込みを1,000回繰り返す | 取り込みのスレッドのメモリの確保が0バイト |
| 10 | 途切れの印を、最初の1回とその後に付ける | 最初を除いた数が `Discontinuities` と一致 |
| 11 | 引数の誤り、Windows以外での呼び出し、`Dispose` の後の操作 | 決めた例外と動作 |
| 12 | 完了の通知が、待つのをやめた後に届く。同時に届く場合を含む | 受け取ったオブジェクトを1回だけ解放する。例外が出ない |

7は、待つ時間を内部で短く指定して試してよい。

### 確認用プログラム（Windows、手動）

`HwSoundMix.Capture.Check` は、自分自身を子として起動し、−50 dBFS以下の合成音を鳴らす。取り込むのは、自分が起動したプロセスの音だけとする。17で指定する自分自身と親は、音を開く前に断られる。マイクは開かず、音も保存しない。結果は、合否、周波数ごとの値、状態だけを表示する。約1分以内に終わること。

| # | 条件 | 期待する結果 |
| ---: | --- | --- |
| 13 | 500 Hzと700 Hzを別のプロセスで同時に鳴らし、両方を別々に取り込む | どちらも、選んだ音が選ばない音より40 dB以上大きい |
| 14 | 取り込みの開始後に、対象が子を起動して900 Hzを鳴らす | 900 Hzが、鳴らしていない1,100 Hzより40 dB以上大きい |
| 15 | 対象が終了し、同じ実行ファイルの別プロセスが鳴り続ける | 1秒以内に `Lost`。待ち行列は無音 |
| 16 | 500 Hzの対象を取り込んで停止し、対象の音を700 Hzに変え、1秒待ってから再開する | 500 Hzが700 Hzより40 dB以上小さい |
| 17 | 起動時刻の違う `ProcessKey`、存在しないプロセス、自分自身、自分の親を指定する | 前の2つは `Lost`、後の2つは `Failed` |
| 18 | 対象が鳴っている間に、STAのスレッドから `GetApps` を呼ぶ | 対象が1件だけ見つかり、`ProcessKey` が一致する。確認用プログラム自身とその先祖は含まれない |
| 19 | 10秒間取り込む | `CapturedFrames` が48万の±2%以内。`Discontinuities` が0 |
| 20 | STAのスレッドから `GetMicrophones` を呼ぶ。存在しないIDと、再生機器のIDで `ForMicrophone` を開始する | 例外が出ない。存在しないIDは `Lost`、再生機器は `Failed`。録音機器は開かない |

周波数ごとの値は、開始から1秒後以降の1秒間について、その周波数の成分だけを計算して比べる。一覧で見つかった機器やアプリの名前は、件数だけを表示し、名前は出さない。

リポジトリの直下で、`dotnet run --project tests/HwSoundMix.Capture.Check` で実行する。合成音は、既定の再生機器から小さく鳴る。

### 本人の確認

実際のマイク、通話アプリ、ブラウザ、USBマイクの抜去は、本人が確かめる。実際の通話を使う前に、[安全と権利](../../AGENTS.md#安全と権利)の条件に従う。

## 未確認事項

- 音量ミキサーでアプリの音量を下げるか消音したときに、取り込む音がどう変わるか。
- 再生機器の音響効果を切ったときに、取り込む音が元の音量と一致するか。
- 再生機器の切り替えや取り外しの間も、ループバックが続くか。
- 管理者として動くアプリや、保護された音声を取り込めるか。
- マイクの音を、モノラルやほかの周波数から48,000 Hzのステレオへ変換できるか。
- 3チャンネル以上のマイクを、Windowsがステレオに変換できるか。
- 約30 msを超えて止まったときに、途切れの印が付くか。
- 多数のアプリを同時に取り込んだときの負荷。

## 出典

1. [Application loopback API Capture Sample](https://learn.microsoft.com/en-us/samples/microsoft/windows-classic-samples/applicationloopbackaudio-sample/)
2. [ActivateAudioInterfaceAsync](https://learn.microsoft.com/en-us/windows/win32/api/mmdeviceapi/nf-mmdeviceapi-activateaudiointerfaceasync)
3. [PROCESS_LOOPBACK_MODE](https://learn.microsoft.com/en-us/windows/win32/api/audioclientactivationparams/ne-audioclientactivationparams-process_loopback_mode)
4. [IAudioClient::Initialize](https://learn.microsoft.com/en-us/windows/win32/api/audioclient/nf-audioclient-iaudioclient-initialize)
5. [IAudioCaptureClient::GetBuffer](https://learn.microsoft.com/en-us/windows/win32/api/audioclient/nf-audioclient-iaudiocaptureclient-getbuffer)
