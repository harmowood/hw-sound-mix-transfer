# M4　録音の独立受け入れテストと Windows 実機測定

[録音の設計と条件 1〜7](m4-recording.md#機器を使わない確認条件) · [開発計画](../development-plan.md) · [Issue #18](https://github.com/harmowood/hw-sound-mix-transfer/issues/18)

**機器なしの確認は 2027-01-01 に完了。実機欄は未測定。** はもうどが 2027-01-07 以降に、本人が了承した Windows 検証環境で実施する。実機の許容値は測定後に決める。以下はすべて合成音を使う。

## 機器なしの確認結果

Windows 11 ビルド 26300、.NET SDK 10.0.405。仮の入出力と時計で実際の AppController、MixEngine、録音処理を動かし、[独立した試験](../../tests/HwSoundMix.M4.Acceptance.Tests/RecordingIndependentAcceptanceTests.cs)で検査した。短い試験では全サンプルを入力から計算した期待 PCM と照合した。リポジトリのルートで実行する。

```powershell
dotnet build HwSoundMix.slnx
dotnet test tests/HwSoundMix.M4.Acceptance.Tests --no-build --filter FullyQualifiedName~RecordingIndependent
dotnet test tests/HwSoundMix.TestTone.Tests --no-build
```

| 条件 | 入力・操作と期待 | 結果 |
| --- | --- | --- |
| 1 | 500、700、1,100 Hz と同期音。全体と音源別の長さ・内容が一致 | 4 本各 240,000 サンプル。同期音は 2,400 と 232,800。各音源の他周波数は最大 −117.88 dBFS |
| 2 | 各音源を順に 1 本除き、残りとその和が −96 dBFS 以下 | 500、700、1,100 Hz の順に和は −116.81、−118.94、−123.03 dBFS |
| 3 | 行ミュート・耳の音量 25%・喪失・50 ms 遅延 | 素材と全体は経路変更の影響なし。喪失後は該当音源が無音。欠番 5 個を全トラックで無音補完し各 22,080 サンプル |
| 4 | 8 個目のコピー途中に録音停止／すべて停止 | 待機中は未確定。どちらも最後の 1 個を含む各 3,840 サンプルで確定。前者は送信と耳が連続、後者は全停止 |
| 5 | あふれ、ディスク満杯、保留中のあふれ、2 本目の改名で失敗 | 安全に終了した保存失敗では両出力継続。保留時は下記の期限で全体エラー。改名失敗時は完了マーカーなし、同秒再開は別フォルダ、既存内容不変 |
| 6 | 停止を保留し仮の時計を進める | 4,999 ms は送信中、5,000 ms で Unconfirmed（`0x800705B4`）。終了確認まで再録音不可、確認後に録音成功 |
| 7 | 90,000 ブロック、同期音 1,000 Hz 各 100 ms | 4 本各 43,200,000 サンプル。先頭位置は 4,800 と 43,190,400。ずれ 0 サンプル、欠落 0、最初の 1,000 ブロックを除く合成スレッドの割り当て 0 バイト |

独立試験 10 件と録音解析試験 45 件に合格した。ハン窓と安定区間の導入後に Windows で `HwSoundMix.slnx` は 1,351 件、`HwSoundMix.Linux.slnf` は 1,269 件が合格し、いずれも失敗・スキップは 0 件。導入前の版は Ubuntu と Windows の CI でも合格した。

条件 7 は書き込みに合わせて仮の時計を進め、新規 WAV の途中の無音だけ書き込みを省略した。ヘッダー・同期音・末尾を保存し、全長を読み戻した。実時間でのディスク負荷や CPU、入出力遅延は次の手順で測る。

## 実機の準備

1. 日付・Windows ビルド・SDK・対象コミット・音源数・出力数・バッファー設定を控える。既に使用を許可された仮想マイク、独立した受け手、ヘッドホンを使う。ドライバーの導入や設定保護の解除は行わない。通話、配信、通知、実音声の入力を止める。
2. まず `dotnet build HwSoundMix.slnx` でビルドしたうえで、`hwtone generate-recording` により 900 秒（43,200,000 サンプル）・48 kHz モノラル 16 ビット PCM の素材 3 本（リポジトリ外）を生成する。各素材の 0.100〜0.200 秒と 899.800〜899.900 秒は 1,000 Hz 同期音、中央の 1〜899 秒は順に 500、700、1,100 Hz、振幅 0.1、開始位相 0、フェードなし（音声編集ソフトで同条件に手動作成してもよい）。中央音の周波数は同期音と同一にできないほか、近すぎる周波数も同期音検出を妨げるため避ける。既存の `generate` は別の短い試験向け。

```powershell
dotnet build HwSoundMix.slnx
$fixtures = Read-Host '素材 WAV の保存先フォルダ（リポジトリ外）'
dotnet run --no-build --project src/HwSoundMix.TestTone.Cli -- generate-recording --out "$fixtures\src1_500hz.wav" --freq 500
dotnet run --no-build --project src/HwSoundMix.TestTone.Cli -- generate-recording --out "$fixtures\src2_700hz.wav" --freq 700
dotnet run --no-build --project src/HwSoundMix.TestTone.Cli -- generate-recording --out "$fixtures\src3_1100hz.wav" --freq 1100
```
3. 独立した再生プロセスを各素材に割り当て、共通の開始合図で先頭から 1 回再生できるよう準備する。物理入力を使う場合は合成音だけを接続できる検証用入力に限定する。各再生元の直接音とモニター出力を分離し、入力へ戻さない。再生開始がずれると、全体では同期音が重なったり打ち消し合ったりする。各音源の `endSample − startSample` を比較すれば、開始時刻の差を除いた経過サンプル数の違いを測れる。
4. アプリを起動し、停止中に設定でリポジトリ外の空の保存先を選ぶ。15 分で 1 本約 86.4 MB、17 本約 1.47 GB に加え比較録音の空きを確保する。音源と送り先を明示して小音量で動作確認する。実際の接続、出力先、受け手を確認してから［送信を開始］する。

```powershell
dotnet --version
git rev-parse --short HEAD
dotnet build HwSoundMix.slnx
dotnet run --no-build --project src/HwSoundMix.App
```

## 15 分の実測

別の PowerShell でアプリが 1 個だけ動いていることを確認する。［録音を開始］し、全音源で再生する。開始と終了の前後は余裕を持たせ、両同期音を切らない。最後まで再生後に［録音を停止］し、仕上げが終わるまで待つ。余白の分だけ総サンプル数は増える。CPU は次の前半を再生直前、後半を終了直後に実行し、論理プロセッサー全体に対する平均を取る。

```powershell
$p = Get-Process -Name HwSoundMix
$cpu0 = $p.TotalProcessorTime.TotalSeconds
$timer = [Diagnostics.Stopwatch]::StartNew()

# 再生終了時
$timer.Stop()
$p.Refresh()
100 * ($p.TotalProcessorTime.TotalSeconds - $cpu0) / $timer.Elapsed.TotalSeconds / [Environment]::ProcessorCount
```

設定した親フォルダ内で今回作成されたセッションを選ぶ。次の入力と変数はローカルだけで扱う。コマンドはリポジトリのルートで実行する。

```powershell
$session = Read-Host '今回のセッションフォルダ'
$cli = 'src/HwSoundMix.TestTone.Cli'
$json = dotnet run --no-build --project $cli -- check-recording $session --sync-freq 1000 --sync-ms 100 --max-drift-samples 0 --json
$exit = $LASTEXITCODE
$result = $json | ConvertFrom-Json
$exit
$result.codes
$result.referenceTrack
$result.tracks | Format-Table file,totalSamples,startSample,endSample,startDriftSamples,startDriftMs,endDriftSamples,endDriftMs
$result.skippedBlocks * 480
```

- 終了 0 は `pass`、1 は `fail`（同期音なし、ずれ超過、漏れ超過）、2 は引数または入力エラー。2 では数値を採用せず、完了マーカー、未確定ファイルの有無、WAV 本数・長さ・形式と指定を確認する。元データを修正して合格扱いにしない。
- JSON の `schema` は 1。`codes` は判定理由。`referenceTrack` は通常 `00_master.wav`。全体で片方でも同期音を検出できなければ、両端を検出できた最初の音源を基準とする。このときも `MISSING_SYNC` で終了 1 になる。基準がなければ null。基準名と測れた値を残す。
- `tracks` の位置は 0 始まりの同期音先頭。ずれは各位置から基準の同じ側の位置を引いた符号付き値（48 サンプルで 1 ms）。`maxDriftSamples` と `maxDriftMs` は両端の絶対値の最大で、最上位は両端を測れたトラックの最大。算出できない値は null。
- 各音源で `endSample − startSample` を計算し、基準の同じ差を引く。例えば開始が基準より 1,944 サンプル遅く、終了が 1,992 サンプル遅ければ、測定中に増えたずれは 48 サンプル（1 ms）。片端が null の行は計算から外す。雑音や機器による音質変化で検出位置が数サンプル揺れ得るため、小さな差は波形と再測定で確認する。
- 同期音は前半と後半に各 1 個、周囲に無音がある孤立音を使う。指定長の窓で正弦波との一致率が 90% 以上の位置を探し、最も一致する窓を採用する。長い連続音や複数候補は避ける。長さは整数 1〜10,000 ms、周波数は 0〜24 kHz の両端を除き、0 Hz と 24 kHz の両方から窓の 1 周期分以上離す。
- `skippedBlocks` は合成の欠番数。480 倍が共通補完フレーム数。ずれと別に確認する。音源単独の途切れは中央の連続音を波形で調べ、想定外の無音の開始位置・長さを記録する。
- 入出力遅延は同じ時計の 2 チャンネルに同期音の入力基準と出力の戻りを同時収録し、同じ立ち上がりの差を 48 で割る。送信の受け手と耳を分けて開始・終了で測る。共通時計で測れない経路は未測定とする。録音ファイル間のずれとは別に記録する。

| 回・基準・音源番号 | 総サンプル | 開始ずれ samples / ms | 終了ずれ samples / ms | 終了 − 開始（サンプル） | 欠番 / 補完フレーム | 単独の音切れ | 平均 CPU % | 送信・耳の遅延 ms（開始／終了） |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 未測定 | — | — | — | — | — | — | — | — |

## 1 本除外したときの回り込み

入力した固有周波数が除外元に実際にあることを波形・スペクトルで確認する。例では 2 番が 700 Hz。番号と周波数を実際の対応に合わせ、各音源で繰り返す。

```powershell
$exclude = (Get-ChildItem -LiteralPath $session -Filter '02_*.wav' -File).Name
dotnet run --no-build --project $cli -- check-recording $session --exclude-track $exclude --exclude-freq 700 --max-leak-db -96 --json
$LASTEXITCODE
```

除外は 1 回につき音源 1 本と周波数 1 個を対で指定する。出力の表示名は伏せてあるため、指定には手元の実ファイル名を使う。

**評価区間**　全音源別トラックのうち、最も遅い開始同期音の先頭から 1 秒後〜最も早い終了同期音の先頭から 1 秒前を共通の安定区間とする。`--sync-ms` が 1,000 を超える場合は、開始側に同期音の長さだけ余裕を取る。全体 WAV は区間の決定に使わない。

録音先頭から 1 秒（48,000 サンプル）刻みで区切り、安定区間に完全に入る窓だけを評価する。各窓に周期ハン窓を掛けて指定周波数の複素 DFT を求め、振幅を補正する。再合成和は同じ時間帯の成分を位相を保って足す。同期音付近、末尾の端数窓など評価対象外の区間は編集ソフトで確認する。窓の端に集中した短い漏れも小さく測られ得る。

1. 終了 2 は入力エラー。終了 1 で `codes` に `NO_LEAK_WINDOW` があれば**漏れ判定不能**。音源別の同期音が 1 つでも欠けた場合や、安定区間に完全な窓が入らない場合に該当する。漏れ関連のレベルはすべて null で、合格にも漏れ検出にも数えない。同期音と録音の長さを確認する。
2. 評価できた場合、除外元の `excludedSourceDbfs` を確認する。振幅 0.1（約 −20 dBFS）の試験音を想定し、成分ゼロ（null）または −60 dBFS 未満なら `WEAK_EXCLUDED_SOURCE` で終了 1。判定を保留し、番号・周波数・再生状態を確認する。
3. 除外元が有効なら、残りの各音源の `leakDbfs` と再合成和の `sumLeakDbfs` を記録する。窓ごとの最大値が −96 dBFS を超えると、個別は `LEAK`、和は `SUM_LEAK` となる。安定区間で再生が途切れるとスペクトルが広がり、漏れと誤判定することがある。検出時は波形で音切れの有無も確認する。
4. 評価区間と除外元が有効で、`LEAK` と `SUM_LEAK` がどちらもなければ漏れは基準内。全体だけが `MISSING_SYNC` のときや `DRIFT` のときは、終了 1 でも漏れを評価できる。同期の結果は別に記録する。

## 停止条件 21 と二重録音

1. [停止条件 21](m3-stop-recovery.md#確認条件) は同じ構成で 2 回行う。受け手の波形も観察し、素材の途中で 1 回目は［録音を停止］、2 回目は［すべて停止］を押す。停止後に識別用の別の合成音（例 1,600 Hz）を再生する。前者では送信と耳で識別音まで連続し、後者では両方とも止まることを確かめる。
2. 両セッションで完了マーカーがあり、未確定ファイルがなく、全 WAV が同じ長さで末尾に識別音がないことを波形で確認する。途中停止で終了同期音がない場合、解析結果 1 の `MISSING_SYNC` と入力エラー 2 を区別する。
3. OBS のローカル録音で、仮想マイクの受信音と元アプリの直接再生が同じトラックに入るようデスクトップ音声を有効にし、短い合成音を録音する。他の入力とモニターは切る。同じゲインでデスクトップ音声を無効にして再録音し、さらに別トラックに分けて録音する。
4. 3 回の同期音先頭をそろえ、ピーク、立ち上がりの重なり、遅れた複製、音色の変化を比較する。分離した各トラックを単独再生して重複経路を特定し、採用する設定と結果を控える。試験後に送信・再生を停止し、設定を元に戻す。

## 公開記録前の確認

- [ ] 記録は匿名の番号・条件・測定値・結果だけにした。
- [ ] WAV、OBS 録画、完了マーカー、設定、端末画面、コマンド履歴、生ログを添付していない。
- [ ] ユーザー名、メール、音源・機器の表示名、プロセスや機器の ID、絶対パス、親フォルダ名を除いた。
- [ ] 未測定と 0 を区別し、機器なしの結果と実機値を分けた。公開は別途許可を得てから行う。
