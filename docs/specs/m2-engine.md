# M2 取得、合成、送り出しをつなぐ設計

[開発計画](../development-plan.md) · [音の取得](m2-capture.md) · [送り先ごとのミックス](m2-mixer.md) · [仮想マイクの受け渡し仕様](m1-mic-interface.md) · 版 2（2026-12-27）

**状態**　実装し、確認条件1〜14の単体テストと、Windows 11（ビルド26300）での確認用プログラム（15〜18、合成音のみ）に合格した。実際の出力機器、仮想マイク、画面とは未接続。Antigravityのレビュー（重大4件、中5件、軽微2件）の指摘を設計に反映した。[#36](https://github.com/harmowood/hw-sound-mix-transfer/issues/36)

取得した音を10 msごとにミキサーへ渡し、送り先ごとの音を出力へ渡す部品を決める。画面とドライバーがなくても動き、機器のないテストですべての動作を試せるようにする。

## 決定の要約

| 項目 | 決定 |
| --- | --- |
| 音を渡す境界 | 入口も出口も[待ち行列](m2-mixer.md#待ち行列)（`AudioQueue`）。機器の処理を、合成のスレッドから直接呼ばない |
| 処理の間隔 | 専用のスレッド1本が、時計を基準に10 msごとに1ブロックを処理する |
| 遅れたとき | 遅れが20 ms未満なら続けて処理して追いつく。20 ms以上なら、その分を飛ばし、前の音も捨てる |
| 登録と選択 | 登録しただけでは無音。登録した後に経路を選ぶ |
| 登録を解除した場所 | 経路の選択を消す。次に登録したものへ引き継がない |
| 停止と再開 | 停止するとすぐに出力を空にする。再開しても、止まっていた間の音を出さない |
| 失われた音源や出力 | その経路だけが無音になる。ほかの経路は続ける。自動で別のものへ切り替えない |

**時計を基準にする理由**　出力ごとに機器の時計が違い、止まっている出力もある。どれか1つの出力に合わせると、その出力が止まったときに全体が止まる。

**待ち行列を境界にする理由**　出力の処理を直接呼ぶと、1つの出力が遅れたときに、ほかの出力も遅れる。待ち行列への書き込みは待たされない。

## 試作で確かめたこと

2026-12-27、Windows 11 Home（ビルド26300）で、10 msごとに700回起きるスレッドの遅れを測った。試作のコードはリポジトリに入れていない。「優先」はMMCSSの `Audio`。負荷は、論理プロセッサと同じ数のスレッドを回し続けた状態。

| 待ち方 | 負荷 | 中央値 | 99% | 最大 | 10 ms以上の遅れ |
| --- | --- | ---: | ---: | ---: | ---: |
| 通常のタイマー | なし | 4.60 ms | 21.98 ms | 23.98 ms | 133回 |
| 高精度タイマー | なし | 0.76 ms | 1.47 ms | 1.71 ms | 0回 |
| 高精度タイマー、優先 | なし | 0.81 ms | 1.36 ms | 7.03 ms | 0回 |
| 高精度タイマー | あり | 3.32 ms | 12.64 ms | 14.30 ms | 40回 |
| 高精度タイマー、優先 | あり | 0.27 ms | 0.59 ms | 0.78 ms | 0回 |

遅れが20 msを超えると音が切れるため、Windowsでは高精度タイマー（`CREATE_WAITABLE_TIMER_HIGH_RESOLUTION` [1]）とMMCSS [2] の両方を使う。

## 範囲

含む：10 msごとの処理、音源と出力の登録と解除、経路の設定、開始と停止、間隔の乱れの記録、偽の出力でのテスト、合成音による確認用プログラム。

含まない：仮想マイクへの接続（[#9](https://github.com/harmowood/hw-sound-mix-transfer/issues/9)と[#12](https://github.com/harmowood/hw-sound-mix-transfer/issues/12)の後）、画面（[#15](https://github.com/harmowood/hw-sound-mix-transfer/issues/15)）、全体の緊急停止（[#16](https://github.com/harmowood/hw-sound-mix-transfer/issues/16)）、録音の保存（[#18](https://github.com/harmowood/hw-sound-mix-transfer/issues/18)）。

## 構成

- `src/HwSoundMix.Engine/`（`net10.0`、MIT、追加の依存なし）。`HwSoundMix.Mixing` だけを参照する。
- `tests/HwSoundMix.Engine.Tests/`（既存と同じ版のMSTest）。WindowsとLinuxの両方で動き、音声機器を使わない。
- `tests/HwSoundMix.Engine.Check/`。Windowsで手動で動かす確認用プログラム。自動テストでは実行しない。

3つとも `HwSoundMix.slnx` に加える。

```csharp
public readonly record struct SourceId(int Slot, int Generation);
public readonly record struct OutputId(int Slot, int Generation);

public enum EngineState { Stopped, Running, Failed }

public readonly record struct EngineStatus(
    EngineState State, int ErrorCode, long Blocks, long SkippedBlocks, double LastDelayMs, double MaxDelayMs);

public sealed class MixEngine : IDisposable     // すべてのメンバーを、どのスレッドから呼んでもよい
{
    public SourceId AddSource(AudioQueue queue);
    public void RemoveSource(SourceId source);
    public OutputId AddOutput(AudioQueue queue);
    public void RemoveOutput(OutputId output);

    public Route GetRoute(SourceId source, OutputId output);
    public void SetRoute(SourceId source, OutputId output, Route route);
    public bool AutoReduce { get; set; }        // 既定は true
    public OutputStats GetStats(OutputId output);

    public EngineStatus Status { get; }
    public void Start();
    public void Stop();
    public void Dispose();                      // Stop と同じ。例外を出さない。2回呼んでもよい
}
```

ミキサーは、常に16音源×8出力で作る。空いた場所は未選択のため、計算されない。`Generation` は登録のたびに増やす。解除した後の古いIDを使うと例外になり、同じ場所に後から登録したものを誤って操作しない。

### 既存の部品への追加

`HwSoundMix.Mixing` に次の3つを加える。既存の動作は変えない。

| 追加するもの | 動作 |
| --- | --- |
| `AudioQueue.Flush()` | 空にし、`Start` の直後と同じように960フレームたまるまで無音を返す。番号と統計は変えず、捨てた数にも、補った無音にも数えない。停止中は何もしない。どのスレッドからでもよい |
| `Mixer.ResetSource(int source)` | その音源の全経路の `from` を0に戻す。`Process` と同時に呼ばない |
| `Mixer.ResetOutput(int output)` | その出力について、`Reset` と同じ内容を戻す。`Process` と同時に呼ばない |

番号が範囲外なら `ArgumentOutOfRangeException` にする。実装のPRで、[ミキサーの設計](m2-mixer.md)の公開する型と動作の表にも加える。

## 出力側の決まり

出力の部品は、`AudioCapture` と同じように自分のスレッドと待ち行列を持ち、次を守る。今回は偽の出力だけを作る。

- `AddOutput` に渡した待ち行列の `Start`、`Stop`、`Write` は `MixEngine` だけが呼ぶ。出力側は `Read`、`Flush`、`Stats` だけを使う。
- 機器の速さに合わせて480フレームずつ `Read` する。足りなければ無音が返る。
- 機器を開いた直後と、開き直した直後に `Flush` を呼ぶ。止まっていた間にたまった音を出さないため。
- 機器が失われたら `Read` をやめる。`MixEngine` は待たされず、待ち行列は古い音から捨てる。

音源側の待ち行列は、[音の取得](m2-capture.md)が `Start`、`Stop`、`Write` を呼ぶ。`MixEngine` は `Read` と `Flush` だけを使い、取得の開始や停止はしない。1つの待ち行列を、同時に2つの `MixEngine` へ登録しない。

## 登録と経路

- 操作（登録、解除、経路の設定、開始、停止）は1つの操作用のロックで直列にする。`Status` と `GetStats` は、停止を待つ間も読める。
- 音源の待ち行列の一覧、出力の待ち行列とその番号の一覧、`MixSettings` を、変わらない1つの「計画」にまとめる。操作のたびに新しい計画を作り、参照を差し替える。音声スレッドは、ブロックの最初に1回だけ読む。
- 登録と解除では、その場所のすべての経路を `(false, 1, false)` に戻す。
- 計画の差し替えは、`Status` のロックの中で行う。ロックの中で待ち行列の操作はしない。音声スレッドは、ふだんはロックを取らずに `Volatile.Read` で読む。
- `AddOutput` は、動作中なら、待ち行列の `Start` を呼んで番号を得てから計画を差し替える。停止中か `Failed` なら、`Start` まで待ち行列を動かさない。
- `RemoveOutput` は、計画を差し替えてから、待ち行列の `Stop` を呼ぶ。処理中のブロックが後から書き込んでも、停止中の待ち行列は受け取らない。
- `RemoveSource` の後、処理中の1ブロックだけ、外した待ち行列を読むことがある。合成済みの音は最大10 ms残る。

音声スレッドは、計画が変わっていたら、`Process` の前に次を行う。変わったかどうかは、待ち行列の参照ではなく `Generation` で場所ごとに比べる。同じ待ち行列を登録し直した場合も、新しいものとして扱う。

1. 登録が変わった音源の場所で `ResetSource` を呼び、新しい待ち行列を `Flush` する。登録前にたまった音を出さないため。
2. 登録が変わった出力の場所で `ResetOutput` を呼ぶ。前の出力向けに保持した10 msを、新しい出力へ渡さないため。
3. `Mixer.Apply` で設定を渡す。

`ResetOutput` を済ませた `Generation` を、出力の場所ごとに記録する。`GetStats` は、指定した出力の `Generation` が記録と違う間（停止中に登録した場合を含む）、初期値の `(1, 0)` を返す。前の出力の値を返さないため。

| 誤り | 例外 |
| --- | --- |
| 待ち行列が `null` | `ArgumentNullException` |
| 登録済みの待ち行列（音源と出力の間の重複を含む）、解除済みか存在しないID | `ArgumentException` |
| 空きがない（17個目の音源、9個目の出力） | `InvalidOperationException` |
| 音量が範囲外 | `ArgumentOutOfRangeException` |
| `Dispose` の後の、`Stop`、`Dispose`、`Status` 以外の操作 | `ObjectDisposedException` |
| 終了を待ちきれなかった後の、登録、解除、経路と `AutoReduce` の変更、`Start` | `InvalidOperationException` |

例外のときは、登録も経路も変えない。

## 10 msごとの処理

`Start` の時刻を0とし、n番目（0から）のブロックの予定を `n × 10 ms` とする。最初のブロックはすぐに処理する。前回からの間隔ではなく予定の時刻まで待つため、誤差がたまらない。時刻は `Stopwatch` で測る。

1. 予定の時刻か、停止の合図を待つ。予定を過ぎていれば待たない。予定より早く起きたら、もう一度待つ。
2. 遅れ（今の時刻 − 予定）を記録する。20 ms以上なら、遅れを10 msで割って切り捨てた数を `SkippedBlocks` に加え、その数だけ予定を先へ進める。
3. 計画を読み、変わっていれば前の節の処理をする。手順2で飛ばしたら、続けて `Mixer.Reset` を呼び、読んだ計画にあるすべての音源を `Flush` する。
4. 音源ごとに `Read` する。空いた場所の入力は0のままにする。
5. `Process` を1回呼び、登録中の出力の待ち行列へ書く。
6. `Blocks` を1増やし、1へ戻る。

遅れが20 ms未満なら、続けて処理するのは2ブロックまでになる。出力の待ち行列は、足りなくなると空になり、960フレーム（2ブロック）たまるまで待つ。2ブロックがまとめて届いた直後に次の予定が来ると、出力が読む前に3ブロックたまり、遅れが10 ms増えたまま残ることがある。次に足りなくなると空に戻るため、これは積み重ならない。続けて処理する数を増やすと、残る遅れも増える。このため20 ms以上は飛ばす。

飛ばすときは、音源にたまった音と、ミキサーが保持する10 msも捨てる。スリープなどで長く止まった後に、止まる前の音を出さないため。`Mixer.Reset` により、`ClippedFrames` も0に戻る。

出力の待ち行列に残る音は10〜20 msなので、遅れが10 msを超えると、出力の読み出しの時機によっては音が切れる。

`LastDelayMs` は最新のブロックの遅れ、`MaxDelayMs` は `Start` からの最大。遅れて音が切れた長さは、出力の待ち行列の `SilenceFrames` で分かる。

音声スレッドでは、メモリの確保、ファイルや通信の処理、ログ出力、操作用のロックの取得をしない。必要な配列は作成時に確保する。`Status` の数は、短いロックか不可分な書き込みで更新する。

音を選んでから出力側が受け取るまでの遅れは、音源の待ち行列（約20 ms）、ミキサー（10 ms）、出力の待ち行列（約20 ms）を合わせて約50 ms。機器と仮想マイクの待ち行列は含まない。経路を外すかミュートすると、合成側で20 ms以内に0になり、出力の待ち行列に残る約20 msの後に無音が届く。すぐに止めるときは、出力を外すか `Stop` を呼ぶ。

### Windowsでの待ち方

- タイマーは、名前を付けず、`CREATE_WAITABLE_TIMER_HIGH_RESOLUTION` と、待機と変更の権限（`SYNCHRONIZE | TIMER_MODIFY_STATE`）で作る。毎回、予定までの残りを相対時間で1回だけ設定する。周期、完了時の呼び出し、許容する遅れ（`TolerableDelay`）は使わない。
- 停止の合図を先頭、タイマーを2番目にして `WaitForMultipleObjects` で待つ。同時なら停止を優先する。
- タイマーを作れないか設定できなければ、`Start` は例外を出さず、`Failed` にして `ErrorCode` で知らせる。精度の低い待ち方へ黙って切り替えない。
- スレッドをMMCSSの `Audio` に登録し、終わるときに同じスレッドで解除する。登録できなくても続ける。取得のスレッドは `Pro Audio` を使うが、試作では `Audio` で足りた。
- Windows以外では、停止の合図を期限付きで待つ。テストのためで、精度は保証しない。

時計と待ち方は内部のインターフェースにし、テストでは時刻を手で進められるようにする。

## 開始と停止

- **`Start`**　動作中なら何もしない。それ以外は、前のスレッドの終了を最大5秒待つ。`Mixer.Reset` を呼び、`Status` の数と `ErrorCode` を0にし、登録中のすべての音源を `Flush` し、出力の待ち行列を `Start` して、新しい番号で計画を作る。その後にスレッドを始める。`Start` が戻った後に書かれた音は捨てない。登録と経路は、停止の前のものを使う。
- **`Stop`**　最初に、登録中の出力の待ち行列をすべて `Stop` し、すぐに無音にする。次に停止の合図を出し、スレッドの終了を最大5秒待って `Stopped` にする。すでに `Failed` なら、状態を残す。
- **処理中の例外**　`Status` のロックの中で失敗の印を付け、最新の計画を取り出す。ロックの外で、その計画の出力の待ち行列をすべて止める。もう一度ロックを取り、停止の合図が先に出ていなければ `Failed` にし、`ErrorCode` に例外の `HResult` を入れる。`AddOutput` は、計画を差し替えるときに同じロックの中で印を確かめ、付いていれば、ロックの外で自分の待ち行列を止める。利用者が `Start` を呼ぶまで再開しない。`Failed` の間も、登録、解除、経路の設定はできる。
- **終了を待ちきれないとき**　`TimeoutException` にし、状態を `Failed`、`ErrorCode` を `0x800705B4` にする。残ったスレッドが使うため、タイマーと停止の合図は解放しない。以後の `Start` は `InvalidOperationException`、`Stop` と `Dispose` は待たずに戻る。`Dispose` は待ちきれなくても例外を出さない。

## 確認条件

### 自動テスト（1〜14）

時刻を手で進められる偽の時計を使い、実際の時間に依存させない。音は[ミキサーの確認条件](m2-mixer.md#確認条件)と同じ周波数の合成音を使う。

| # | 条件 | 期待する結果 |
| ---: | --- | --- |
| 1 | 音源4つと出力3つを登録し、経路を選ばずに動かす | 全出力の全サンプルが0 |
| 2 | A向けにBと本人、B向けにAと本人、全体に3音を選ぶ。第4音は選ばない | 選んだ音だけが届く。第4音を最大にした場合と無音の場合で、全出力がビット単位で一致 |
| 3 | 1つの音源の待ち行列を途中で止める。別に、書き込みだけを止める | その音だけが消え、ほかの音と出力は、止めない場合と一致 |
| 4 | 1つの出力の `Read` を止め、1秒後に `Flush` して再開する | ほかの出力は止めない場合と一致。再開した出力に、止まっていた間の音が出ない |
| 5 | 音源を外し、同じ場所に別の音源を登録する。同じ待ち行列を登録し直す場合と、1ブロックの間に外して登録する場合を含む | 経路を選ぶまで無音。前の音源の音は最大10 msで消える。登録前にたまった音が出ない |
| 6 | 出力を外し、同じ場所に別の出力を登録し、別の経路を選ぶ。1ブロックの間に行う場合を含む | 新しい出力に、前の出力向けの音が1サンプルも出ない |
| 7 | 解除した古いIDで、経路の設定と解除をする | `ArgumentException`。同じ場所の新しい登録が変わらない。`GetRoute` と `GetStats` も同じ |
| 8 | 停止し、音源に別の音を書き続け、再開する。止める時間を50 msと1秒にする。停止中に出力を登録する場合を含む | 停止した直後に全出力が無音。再開後に、停止前と停止中の音が出ない。再開の直後に書いた音は出る。経路は残り、`Status` の数は0から始まる。停止中に登録した出力は、再開まで動かない |
| 9 | 時計を10 ms、19 ms、20 ms、100 ms、10秒遅らせる。19 msの遅れを50回繰り返す。遅れている間に音源を外す場合と、予定より早く起きる場合を含む | 20 ms未満は飛ばさず追いつく。20 ms以上は飛ばした数が一致し、その前の音が出ない。出力の待ち行列の残りの最大は、遅れる前より480フレームを超えて増えず、繰り返しても積み重ならない。外した音源を読まない。記録する遅れは0以上 |
| 10 | 処理中に例外を起こす。`Stop`、`AddOutput` と重なる場合と、タイマーを作れない場合を含む | `Failed` で全出力が無音。動いたままの待ち行列がない。`Stop` が先なら `Stopped`。`Start` で再開できる |
| 11 | 複数のスレッドから、開始、停止、登録、解除、経路の設定を繰り返す | 決めた例外以外が出ず、止まらない。音声スレッドは同時に2本以上動かない |
| 12 | スレッドの終了を待ちきれない場合 | 決めた例外と `Failed`、`ErrorCode`。待つ間も `Status` と `GetStats` を読める。`Dispose` は例外を出さず、2回呼べる。その後の操作は例外の表のとおり |
| 13 | 準備の後、1,000ブロックを処理する | 音声スレッドのメモリの確保が0バイト |
| 14 | 例外の表の各行。`Flush`、`ResetSource`、`ResetOutput` の単体の動作。`AutoReduce` の既定と切り替え。出力を入れ替えた直後の `GetStats` | 決めた例外と動作。例外のときは状態が変わらない。`AutoReduce` は既定が入で、切ると大きな音で `ClippedFrames` が増える。入れ替えた直後の値は `(1, 0)` |

12は、待つ時間を内部で短く指定して試してよい。

### 確認用プログラム（Windows、手動、15〜18）

`HwSoundMix.Engine.Check` は、自分自身を子として4つ起動し、−50 dBFS以下の合成音（500、700、1,100、1,700 Hz）を鳴らす。それぞれを[音の取得](m2-capture.md)で取り込み、`MixEngine` に通し、偽の出力3つで受け取る。取り込むのは自分が起動したプロセスの音だけとし、マイクは開かず、音も保存しない。音を鳴らす部分は、`HwSoundMix.Capture.Check` の `TonePlayer.cs` をプロジェクトファイルのリンク（`Compile Include`）で共用する。約1分以内に終わること。

| # | 条件 | 期待する結果 |
| ---: | --- | --- |
| 15 | 2と同じ経路で動かす | 各出力で、選んだ音のうち最も小さいものが、選ばない音のどれよりも40 dB以上大きい |
| 16 | 動作中に、1つの子を終了させる | その音源だけが `Lost`。1秒後に、ほかの選んだ音が、終了した音より40 dB以上大きい |
| 17 | 停止し、すべての経路の選択を消して再開し、経路を1つだけ選ぶ | 選ぶまで全出力が0。選んだ後は、その音だけが届く |
| 18 | 7秒間動かして止める。次に、論理プロセッサと同じ数のスレッドで負荷をかけ、`Start` からやり直して7秒間動かす | どちらも `SkippedBlocks` が0。`MaxDelayMs` と、出力ごとの `SilenceFrames` を、それぞれ表示する |

40 dBは[音の取得の確認条件](m2-capture.md#確認用プログラムwindows手動)と同じ値。合成だけの漏れの許容値は[漏れの測定](m2-leak-test.md)で決める。

## 未確認事項

- 省電力の状態、画面を閉じた状態、長時間の動作で、高精度タイマーの間隔が保たれるか。
- スリープからの復帰後に、取得と出力が続くか。
- 音源、この部品、出力の時計のずれで、15分間に音切れが何回起きるか。[#18](https://github.com/harmowood/hw-sound-mix-transfer/issues/18)で測る。
- 仮想マイク側の待ち行列（100 ms）を含めた全体の遅れが、会話に支障のない長さか。

## 出典

1. [CreateWaitableTimerExW](https://learn.microsoft.com/en-us/windows/win32/api/synchapi/nf-synchapi-createwaitabletimerexw)
2. [Multimedia Class Scheduler Service](https://learn.microsoft.com/en-us/windows/win32/procthread/multimedia-class-scheduler-service)
