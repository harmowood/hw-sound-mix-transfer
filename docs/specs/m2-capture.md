# M2 音の取得の設計

[開発計画](../development-plan.md) · [送り先ごとのミックス](m2-mixer.md) · [AIの役割分担](../ai-roles.md) · 版 1（2026-12-27）

**状態**　設計案。レビューと実装は未着手。[#32](https://github.com/harmowood/hw-sound-mix-transfer/issues/32)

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

2026-12-27、Windows 11 Home（ビルド26300）で、合成した正弦波だけを鳴らして確かめた。試作のコードはリポジトリに入れていない。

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

### マイク

使用できる状態（`DEVICE_STATE_ACTIVE`）の録音機器だけを返す。既定の機器に印は付けず、自動で選ばない。

### アプリ

1. 使用できるすべての再生機器の音声セッションを調べ、終了していないセッションのプロセスを集める。システム音と、このアプリ自身は除く。
2. 親が同じ実行ファイル（完全なパスが一致）で、親の起動時刻が子以前なら、親へさかのぼる。このアプリ自身に達したら、その手前で止める。ブラウザのように音を別のプロセスで鳴らすアプリを、1つにまとめるため。
3. 同じ `ProcessKey` を1つにまとめる。

`Name` は実行ファイルの名前にする。ウィンドウの題名は、通話相手の名前などを含むため使わない。情報を読み取れないプロセスは一覧に出さない。

選んだアプリが起動した別のアプリの音も、子孫なら入る。親と子孫の両方を選ぶと、同じ音が2回入る。画面での注意は[#15](https://github.com/harmowood/hw-sound-mix-transfer/issues/15)で扱う。

## 開始と停止

1つの `AudioCapture` が専用のスレッドを1本持つ。COMの作成から解放までを、このスレッドで行う。`Start` と `Stop` は1つのロックで直列にする。

| 状態 | 意味 |
| --- | --- |
| `Stopped` | 作成直後と、`Stop` の後 |
| `Starting` | 開いている途中 |
| `Running` | 取り込み中 |
| `Lost` | 動作中に、機器かアプリが失われた |
| `Failed` | 開けなかった、または動作中にほかのエラーが起きた |

- **`Start`**　`Starting` か `Running` なら何もしない。それ以外は、前のスレッドの終了を待ち、`Queue.Start()` で得た番号を渡して新しいスレッドを始め、すぐに戻る。
- **`Stop`**　最初に `Queue.Stop()` を呼び、すぐに無音にする。次に停止の合図を出し、スレッドの終了を最大5秒待つ。
- **終了を待ちきれないとき**　`Stop` は `TimeoutException` にし、状態を `Failed` にする。この `AudioCapture` は再び開始できず、`Start` は `InvalidOperationException` にする。新しく作り直せば、待ち行列も別になるため、古いスレッドの影響を受けない。`Dispose` は例外を出さない。
- **スレッドが自分から終わるとき**　先に `Queue.Stop()` を呼び、次に状態を `Lost` か `Failed` にする。
- 開く途中で停止の合図が来たら、開くのをやめる。取り込みを始める直前にも合図を確かめる。

`ErrorCode` はWindowsのHRESULTで、エラーがなければ0。`Start` で `CapturedFrames`、`Discontinuities` とともに0に戻し、停止後は次の `Start` まで残す。

### アプリの音を開く手順

1. プロセスのハンドルを開き、起動時刻が `ProcessKey` と一致するか確かめる。一致しないか、すでに終了していれば `Lost`。権限などで開けなければ `Failed`。ハンドルは取得が終わるまで閉じない。開いている間は、Windowsが同じプロセスIDを別のプロセスに割り当てないため。
2. 自分自身か、自分の先祖のプロセスなら `Failed`（`E_INVALIDARG`）にする。このアプリの出力を取り込み、音が回るのを防ぐ。
3. `ActivateAudioInterfaceAsync` に `VAD\Process_Loopback` と、対象とその子孫を含める指定を渡す。完了を最大5秒待つ。
4. 共有モードで `LOOPBACK`、`EVENTCALLBACK`、`AUTOCONVERTPCM`、`SRC_DEFAULT_QUALITY` を指定して初期化する。

プロセスが終了しても無音が届き続けるため、終了はプロセスのハンドルで検出し、`Lost` にする。子孫が残っていても止める。

### マイクを開く手順

1. IDで機器を取得する。再生用の機器なら `Failed`（`E_INVALIDARG`）。使用できない状態か、見つからなければ `Lost`。
2. 共有モードで `EVENTCALLBACK`、`AUTOCONVERTPCM`、`SRC_DEFAULT_QUALITY` を指定して初期化する。

動作中の `AUDCLNT_E_DEVICE_INVALIDATED`（`0x88890004`）は `Lost`、ほかのエラーは `Failed` にする。IDで開くため、Windowsの既定の機器が変わっても別の機器へ移らない。

## 取り込み

1. 停止の合図、プロセスの終了、音の到着の順に優先して待つ。2秒間何も届かなければ `Failed`（`HRESULT_FROM_WIN32(ERROR_TIMEOUT)`）にする。
2. 届いている音を、なくなるまで読む。1回分ごとに停止の合図を確かめる。
3. 無音の印（`AUDCLNT_BUFFERFLAGS_SILENT`）があれば、渡された領域を読まず、0を書き込む。
4. それ以外は、480フレームずつ `SampleConverter.ToMono` でモノラルにし、`Queue.Write` に渡す。1回の量は480とは限らないものとして扱う。
5. 途切れの印（`AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY`）は、最初の1回を除いて数える。音は補わない。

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
| 3 | 開くときに失敗する。機器の喪失、プロセスの終了、時刻の不一致、権限の不足、時間切れを含む | 表のとおり `Lost` か `Failed`。`ErrorCode` が一致し、待ち行列は無音 |
| 4 | 動作中に3の各エラーを起こす | その取得だけが止まる。同時に動く別の取得は続く。自動で開き直さない |
| 5 | 停止して別の音で再開する。開く途中と、1回分を処理している途中の停止を含む | 前の音が出ない。`Stop` から戻った後に書き込まれない |
| 6 | 2つのスレッドから `Start` と `Stop` を500回ずつ呼ぶ | 終わる。同時に開いている数は1以下で、開いた数と閉じた数が一致 |
| 7 | 閉じる処理が終わらない | `Stop` は約5秒で `TimeoutException`。待ち行列は最初から無音。再び開始できない |
| 8 | 親をさかのぼる。同じ実行ファイル、別の実行ファイル、親の終了、親のIDの再利用、循環を含む | 規則どおり。必ず終わる |
| 9 | 準備の後、取り込みを1,000回繰り返す | 取り込みのスレッドのメモリの確保が0バイト |
| 10 | 途切れの印を、最初の1回とその後に付ける | 最初を除いた数が `Discontinuities` と一致 |
| 11 | 引数の誤り、Windows以外での呼び出し | 決めた例外 |

7は、待つ時間を内部で短く指定して試してよい。

### 確認用プログラム（Windows、手動）

`HwSoundMix.Capture.Check` は、自分自身を子として起動し、−50 dBFS以下の合成音を鳴らす。取り込むのは、自分が起動したプロセスの音だけとする。マイクは開かず、音も保存しない。結果は、合否、周波数ごとの値、状態だけを表示する。約1分以内に終わること。

| # | 条件 | 期待する結果 |
| ---: | --- | --- |
| 12 | 500 Hzと700 Hzを別のプロセスで同時に鳴らし、両方を別々に取り込む | どちらも、選んだ音が選ばない音より40 dB以上大きい |
| 13 | 取り込みの開始後に、対象が子を起動して900 Hzを鳴らす | 900 Hzが入る |
| 14 | 対象が終了し、同じ実行ファイルの別プロセスが鳴り続ける | 1秒以内に `Lost`。待ち行列は無音 |
| 15 | 停止し、対象の音を500 Hzから700 Hzに変えてから再開する | 500 Hzが700 Hzより40 dB以上小さい |
| 16 | 起動時刻の違う `ProcessKey`、存在しないプロセス、自分自身を指定する | 前の2つは `Lost`、自分自身は `Failed` |
| 17 | 対象が鳴っている間に `GetApps` を呼ぶ | 対象が1件だけ見つかり、`ProcessKey` が一致する。確認用プログラム自身は含まれない |
| 18 | 10秒間取り込む | `CapturedFrames` が48万の±2%以内。`Discontinuities` が0 |

### 本人の確認

実際のマイク、通話アプリ、ブラウザ、USBマイクの抜去は、本人が確かめる。実際の通話を使う前に、[安全と権利](../../AGENTS.md#安全と権利)の条件に従う。

## 未確認事項

- 音量ミキサーでアプリの音量を下げるか消音したときに、取り込む音がどう変わるか。
- 再生機器の音響効果を切ったときに、取り込む音が元の音量と一致するか。
- 再生機器の切り替えや取り外しの間も、ループバックが続くか。
- 管理者として動くアプリや、保護された音声を取り込めるか。
- 3チャンネル以上のマイクを、Windowsがステレオに変換できるか。
- 約30 msを超えて止まったときに、途切れの印が付くか。
- 多数のアプリを同時に取り込んだときの負荷。

## 出典

1. [Application loopback API Capture Sample](https://learn.microsoft.com/en-us/samples/microsoft/windows-classic-samples/applicationloopbackaudio-sample/)
2. [ActivateAudioInterfaceAsync](https://learn.microsoft.com/en-us/windows/win32/api/mmdeviceapi/nf-mmdeviceapi-activateaudiointerfaceasync)
3. [PROCESS_LOOPBACK_MODE](https://learn.microsoft.com/en-us/windows/win32/api/audioclientactivationparams/ne-audioclientactivationparams-process_loopback_mode)
4. [IAudioClient::Initialize](https://learn.microsoft.com/en-us/windows/win32/api/audioclient/nf-audioclient-iaudioclient-initialize)
5. [IAudioCaptureClient::GetBuffer](https://learn.microsoft.com/en-us/windows/win32/api/audioclient/nf-audioclient-iaudiocaptureclient-getbuffer)
