# M2 送り先ごとのミックスの設計

[開発計画](../development-plan.md) · [仮想マイクの受け渡し仕様](m1-mic-interface.md) · [テスト音の仕様](m0-test-tone.md) · 版 1（2026-12-27）

**状態**　単体の部品を実装し、確認条件1〜17の単体テストに合格した。録音機器、仮想マイクとの接続と、実際の音での確認は未着手。[本人の決定](#本人の決定)と、Antigravityのレビュー（重大3件、中6件、軽微5件）、再レビュー（中1件、軽微2件）の指摘を設計に反映した。[#13](https://github.com/harmowood/hw-sound-mix-transfer/issues/13)

送り先ごとに、選んだ音だけを合成するC#の部品を決める。ドライバー、画面、録音機器がなくても、すべての確認条件を試せるようにする。

## 決定の要約

| 項目 | 決定 |
| --- | --- |
| 内部の形式 | 48,000 Hz、モノラル、32ビット浮動小数点。±1.0が最大 |
| 処理の単位 | 1ブロック480フレーム（10 ms） |
| 経路 | 音源×送り先の表。経路ごとに、選択、音量、ミュートを持つ |
| 初期状態 | すべての経路が未選択で無音 |
| 無効な経路 | 加算を行わない。0を掛けて足す方法は使わない |
| 音量の変更 | 1ブロックかけて直線で変える。変更後は指定値と完全に一致する |
| 音割れの防止 | 送り先ごとに自動で音量を下げる。上限は0.891（約−1 dBFS）。設定で切れる。遅れは設定にかかわらず10 ms |
| 音が足りないとき | 足りない分だけ無音。直前の音を繰り返さない |
| 音がたまりすぎたとき | 古い音を捨てる |

0を掛ける方法を使わないのは、入力に非数（NaN）や無限大があると、0を掛けても結果が0にならないため。

## 本人の決定

2026-12-27に決定。

1. 音が重なって上限を超えそうなときは、自動で音量を下げる。これを既定とし、設定で変更できるようにする。
2. 送る音はモノラル。ステレオへの拡張は、必要になったときに検討する。
3. 実装はAntigravityが担当する。受け入れテスト（[#14](https://github.com/harmowood/hw-sound-mix-transfer/issues/14)）は、実装担当を外す決まりによりCodexに交代する。

## 範囲

| 部品 | 内容 | この設計で扱うか |
| --- | --- | --- |
| 合成 | 経路の表、音量、音割れの防止 | 扱う |
| 待ち行列 | 音源の取り込みと合成の間、合成と出力の間 | 扱う |
| 形式変換 | 16ビットと32ビット浮動小数点、1〜2チャンネル | 扱う |
| 音の取得 | マイク、プロセス別ループバック | [音の取得の設計](m2-capture.md)（[#32](https://github.com/harmowood/hw-sound-mix-transfer/issues/32)） |
| 音の出力 | 仮想マイク、試聴 | 別のIssue。M1の合格後 |

2つのアプリへ別々のミックスを送るには、仮想マイクが2本必要になる。M1のドライバーは1本なので、実際のアプリを使う相互転送の前に、[2本目を追加する作業](m2-second-virtual-mic.md)が必要。

## 構成

`src/HwSoundMix.Mixing/`（`net10.0`、MIT、追加の依存なし）と `tests/HwSoundMix.Mixing.Tests/`（既存と同じ版のMSTest）を作り、`HwSoundMix.slnx` に加える。名前空間は `HwSoundMix.Mixing`。WindowsとLinuxの両方で動くこと。公開する型は次の範囲にとどめる。

```csharp
public static class MixFormat
{
    public const int SampleRate = 48_000, BlockFrames = 480;
    public const int MaxSources = 16, MaxOutputs = 8;
    public const float MaxGain = 2f;
}

public readonly record struct Route(bool Enabled, float Gain, bool Muted);

public sealed class MixSettings          // 作成後に変わらない
{
    public MixSettings(int sources, int outputs);   // 全経路が (false, 1, false)、AutoReduce は true
    public int Sources { get; }
    public int Outputs { get; }
    public bool AutoReduce { get; }                 // 自動で音量を下げるか。全送り先に共通
    public Route this[int source, int output] { get; }
    public MixSettings With(int source, int output, Route route);
    public MixSettings WithAutoReduce(bool enabled);
}

public readonly record struct OutputStats(float Reduction, long ClippedFrames);

public sealed class Mixer
{
    public Mixer(int sources, int outputs);         // 設定は new MixSettings(sources, outputs) から始まる
    public void Apply(MixSettings settings);        // どのスレッドからでもよい
    public void Process(ReadOnlySpan<float> inputs, Span<float> outputs);
    public void Reset();                            // Process と同時に呼ばない
    public void ResetSource(int source);            // その音源の全経路の from を0に戻す。Process と同時に呼ばない
    public void ResetOutput(int output);            // その出力について Reset と同じ内容を戻す。Process と同時に呼ばない
    public OutputStats GetStats(int output);        // どのスレッドからでもよい
}

public readonly record struct QueueStats(int QueuedFrames, long SilenceFrames, long DroppedFrames);

public sealed class AudioQueue                      // すべてのメンバーを、どのスレッドから呼んでもよい
{
    public int Start();                             // 空にして動かし、新しい番号を返す
    public void Stop();
    public void Flush();                            // 空にし、960フレームたまるまで無音を返す。番号と統計は変えない
    public void Write(int session, ReadOnlySpan<float> samples);
    public void Read(Span<float> block);            // 長さは480だけ。必ず全体を書く
    public QueueStats Stats { get; }
}

public enum SampleFormat { Int16, Float32 }         // どちらもリトルエンディアン

public static class SampleConverter
{
    // 変換したフレーム数を返す。destination は変換後のフレーム数以上の長さが必要
    public static int ToMono(ReadOnlySpan<byte> source, SampleFormat format,
        int sampleRate, int channels, Span<float> destination);
    // destination は source 以上の長さが必要。余った部分は変えない
    public static void ToInt16(ReadOnlySpan<float> source, Span<short> destination);
}
```

- `inputs` は音源0の480フレーム、音源1の480フレームの順に並べる。`outputs` も同じ。2つの領域が重なる呼び出しは対象外とする。
- 時計は持たない。`Process` を呼ぶ間隔は呼び出し側が決める。10 msごとに呼ぶ部品は[取得、合成、送り出しをつなぐ設計](m2-engine.md)で決める。

| 誤り | 例外 |
| --- | --- |
| 音源・送り先の数や番号が範囲外、`Gain` が0〜2の外か非数・無限大 | `ArgumentOutOfRangeException` |
| `Apply` に `null` | `ArgumentNullException` |
| `Apply` の設定と `Mixer` の大きさが違う、領域の長さが違う・足りない・フレームの途中で終わる | `ArgumentException` |
| 48,000 Hz以外、1〜2チャンネル以外、未定義の `SampleFormat` | `NotSupportedException` |

例外のときは、状態も出力先も変えない。

## 合成

1. `Process` の最初に、最新の `MixSettings` を1回だけ読む。途中で設定が変わっても、次のブロックから使う。`Apply` は参照の差し替えだけとし、ロックを取らない。
2. 経路の目標の音量は、選択されていてミュートされていなければ `Gain`、それ以外は0とする。
3. 前のブロックの終わりの音量を `from`、目標を `to` とする。どちらも0なら、入力を読まずに飛ばす。
4. 入力の非数と無限大を0にし、残りを±8に収めてから、音量を掛けて加算する。±8は通常の最大の8倍で、ふつうの音には影響しない。全音源を足しても256以下になり、計算があふれない。
5. n番目（0〜479）の音量は `from + (to − from) × (n + 1) / 480`。479番目は計算せず、`to` をそのまま使う。
6. 送り先ごとに音割れを防ぐ。

### 音割れの防止

送り先ごとに1ブロックを保持し、10 ms遅らせて出す。最初に保持するのは無音のブロック。

- ブロックkの最大の絶対値を `p(k)` とし、必要な倍率を `r(k) = min(1, 0.891 / p(k))` とする。`p(k)` が0なら1。`AutoReduce` が切なら、常に1とする。
- ブロックk−1とkの境目の倍率を `b(k) = min(r(k−1), r(k), b(k−1) × 1.0593)` とする。1.0593は0.5 dBで、音量を戻す速さは毎秒50 dBになる。`b` の初期値は1。
- ブロックkを受け取ったら、保持していたブロックk−1のn番目に `b(k−1) + (b(k) − b(k−1)) × (n + 1) / 480` を掛けて出す。479番目は `b(k)` をそのまま使う。
- 最後に、`AutoReduce` が入なら±0.891、切なら±1.0に収める。

`AutoReduce` が入の間は、両端の倍率がどちらも `r(k−1)` 以下なので、途中も含めて上限を超えない。最後に収める処理は計算の丸めのため。`AutoReduce` が入で倍率が1のままなら、入力の値をそのまま出す。切のときは、倍率が1でも±1.0に収めて `ClippedFrames` を数える。

`r(k−1)` は、`p(k−1)` と今のブロックの設定から求める。切から入に変えた直後の1ブロックは、大きすぎる音が割れることがある。設定を変えても遅れは変わらず、音は飛ばない。

`OutputStats` は画面の警告に使う。`Reduction` は最新の `b(k)`。`ClippedFrames` は、最後に収める直前の絶対値が1.0を超えたフレーム数で、`Reset` で0に戻す。

## 待ち行列

容量は9,600フレーム（200 ms）。すべてのメンバーを1つの短いロックで守る。ロックの中では配列の複写と数の更新だけを行う。停止と動作中の2つの状態を持ち、停止から始まる。

| 出来事 | 動作 |
| --- | --- |
| `Start` | 空にし、番号を1増やし、統計を0にして動作中にする。960フレーム（20 ms）たまるまで無音を返す。動作中に呼んでも同じ |
| `Write`、停止中か、番号が今のものと違う | 捨てる。統計に数えない |
| `Write`、動作中 | 容量を超えたら、古い音から捨てて数える。9,600より長い入力は末尾の9,600だけを残し、残りは捨てた数に入れる |
| `Read`、停止中 | 無音。統計に数えない |
| `Read`、残りが4,800を超える | 古い音を捨てて960まで減らし、捨てた数を数えてから渡す。止まった後に、大きな遅れが残り続けるのを防ぐ |
| `Read`、残りが480未満 | ある分を渡し、残りは0にする。再び960たまるまで無音を返す |
| `Stop` | 空にして停止する。`SilenceFrames` と `DroppedFrames` は次の `Start` まで残す |
| `Flush` | 動作中なら空にし、`Start` の直後と同じように960フレームたまるまで無音を返す。番号と統計は変えず、捨てた数にも、補った無音にも数えない。停止中は何もしない |

`SilenceFrames` は、足りずに補った分と、その後に960たまるのを待つ間の無音を数える。`Start` 直後に960たまるのを待つ間は数えない。

音源と出力の機器の時計がずれると、たまりすぎか不足がときどき起き、そこで音が途切れる。15分間のずれはM4で測り、必要なら速さを補正する。

## 形式変換

- 16ビットの入力は32,768で割る。浮動小数点の入力は値を変えない。非数と無限大は合成で0にする。
- ステレオは左右の平均にする。左右が同じ音なら音量は変わらず、片側だけの音は6 dB小さくなる。
- `ToInt16` は、非数と無限大を0にし、±1.0に収め、32,767を掛けて四捨五入する（`MidpointRounding.AwayFromZero`）。
- 周波数の変換は、取得の段階でWindowsに任せる。詳細は[音の取得の設計](m2-capture.md)。

## 停止したときに残る音

- 経路を外すかミュートすると、音量を下げる10 msと保持の10 msを合わせ、20 ms以内に完全な0になる。
- 音源を止めると、待ち行列の音は出さない。合成済みの最大10 msだけが残る。
- 出力を止めるときは `Reset` を呼ぶ。保持した音を無音に、倍率を1に、全経路の `from` を0に、`ClippedFrames` を0に戻す。適用済みの設定は残すため、選択済みの経路は0から音量を上げる。

全体の緊急停止は[#16](https://github.com/harmowood/hw-sound-mix-transfer/issues/16)で設計する。

## 音声スレッドの決まり

`Process`、`Read`、`Write`、形式変換では、メモリの確保、ファイルや通信の処理、ログ出力、画面の待ち合わせをしない。必要なメモリは作成時に確保する。

## 確認条件

すべて単体テストで確かめる。音源はA、B、本人、対象外の第4音とし、周波数は500、700、1,100、1,700 Hzを使う。どれも1秒間にちょうど整数回振動するため、1秒分の測定でほかの音の成分が混ざらない。指定がなければ `AutoReduce` は入。

| # | 条件 | 期待する結果 |
| ---: | --- | --- |
| 1 | 作成直後、全音源に音を入れる | 全送り先の全サンプルが0 |
| 2 | A向けにBと本人、B向けにAと本人、全体に3音を選ぶ。合計が上限以下 | 出力のブロック2以降と、選んだ音の合計のブロック1以降の差が1e-6以下 |
| 3 | 2で、第4音とA向けのA、選択済みでミュートした経路の音を、最大音量にした場合と無音にした場合を比べる | 対象の送り先の出力がビット単位で一致 |
| 4 | 無効な経路の入力を非数と無限大にする | 出力はすべて有限で、3と同じ |
| 5 | 有効な経路の入力に、非数、無限大、`float.MaxValue` を混ぜる | 非数と無限大は0、大きな値は±8として扱う。出力は有限で0.891以下。通常の音に戻してから2秒以内に倍率が1に戻る |
| 6 | 音量を下げる処理が働かない範囲で、一定値の入力を再生し、ミュート、解除、音量変更をする | 変化は1ブロックで終わる。隣り合うサンプルの倍率の差が `変更幅 / 480 + 1e-6` 以下。ミュートの20 ms後から完全な0 |
| 7 | 3音を最大の音量で同じ位相にし、音量2で合成する。急に大きくする場合を含む | 絶対値が0.891を超えない。小さくしてから1秒以内に倍率が1に戻る |
| 8 | 7を `AutoReduce` 切で行う。再生中に入と切を切り替える | 切では倍率が1に戻り、±1.0で止まり、`ClippedFrames` が実際の数と一致。入にした次のブロックから0.891を超えない。切り替えで遅れが変わらない |
| 9 | 待ち行列が空になり、その後に別の音を960フレーム以上書く | 不足分は0。前の音が出ない。`SilenceFrames` が一致 |
| 10 | `Start` の前、`Stop` の後、再開の後に、古い番号と推測した番号で書き込む | 受け取らない。前の音が出ない |
| 11 | 読み出しを止めたまま容量を超えて書き、再開する。1回で9,600より長く書く場合を含む | 新しい側の960フレームから順に出る。捨てた数が一致 |
| 12 | 音量を下げている途中で `Reset` し、無音を入れる。別に、`Reset` の直後に一定値を入れる | 前の音が出ない。倍率が1に戻る。設定が残り、0から1ブロックで上がる |
| 13 | 別のスレッドから設定を切り替え続ける。待ち行列を2スレッドで読み書きする | 1ブロックの中で新旧の設定が混ざらない。待ち行列の音の順序が保たれる |
| 14 | 準備の後、`Process`、`Read`、`Write`、形式変換を1,000回呼ぶ | メモリの確保が0バイト（`GC.GetAllocatedBytesForCurrentThread`） |
| 15 | 16ビットと浮動小数点、モノラルとステレオで同じ音を入れる。16ビットの全値を往復する | 差が16ビットの1段階以下 |
| 16 | `ToInt16` に範囲外、非数、無限大を入れる | 範囲外は±32,767、非数と無限大は0 |
| 17 | 例外の表の各行 | 表の例外。状態と出力先が変わらない |

録音を使う漏れの測定と許容値は[#14](https://github.com/harmowood/hw-sound-mix-transfer/issues/14)で決める。

`AutoReduce` を切ると、同時ピークで音が割れることがある。[#13](https://github.com/harmowood/hw-sound-mix-transfer/issues/13)の「音割れがない」という完了条件は、既定の入の状態で確かめる。

## 未確認事項

- 待ち行列の20 msと100 msで、実際の機器の揺れを吸収できるか。
- 自動で音量を下げたときに、会話の音が自然に聞こえるか。
