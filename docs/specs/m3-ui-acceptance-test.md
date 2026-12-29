# M3 操作画面の受け入れテスト

[#15](https://github.com/harmowood/hw-sound-mix-transfer/issues/15) の機器を使わない範囲。[操作画面の設計の確認条件](m3-ui.md#確認条件)から期待値を決めた。2026-12-28、Windows 11（ビルド26300）、.NET SDK 10.0.405、基準コミット `c5a8be8`。ソリューションのビルドは警告・エラーとも0件で、全414件に合格した。操作画面の受け入れテスト112件（App.Core 104件、WPF 8件）を5回繰り返し、毎回全件合格、スキップ0件だった。

[App.Core のテスト](../../tests/HwSoundMix.M3.Acceptance.Tests/) は `net10.0`。[WPF のテスト](../../tests/HwSoundMix.M3.Wpf.Acceptance.Tests/) は `net10.0-windows` で、キーの振り分け、読み上げ用の名前、音量バーの UI Automation に絞った。Linux 用フィルターは Windows でビルドし、Linux 上の実行は未確認。

## 実行方法

リポジトリ直下で実行する。Linux では最初の2行の `HwSoundMix.slnx` を `HwSoundMix.Linux.slnf` に替え、最後の行を省く。

```powershell
dotnet build HwSoundMix.slnx
dotnet test HwSoundMix.slnx --no-build
dotnet test tests/HwSoundMix.M3.Acceptance.Tests --no-build
dotnet test tests/HwSoundMix.M3.Wpf.Acceptance.Tests --no-build
```

[独自の試験用部品](../../tests/HwSoundMix.M3.Acceptance.Tests/Bench.cs)で取得元、送り先、一覧、保存先、時計を置き換えた。音声は 48 kHz、1ブロック480サンプル。音源を区別できるように、通常は +0.25 と −0.125 の合成信号を使った。実際の `MixEngine` を偽のタイマーで10 msずつ進め、出力キューを読む。初期バッファが960サンプルなので、毎回読み出すと合成より1ブロック遅れる。条件17・24はこの遅れを含めて参照側と全サンプルを比較した。

開始や停止などをイベントで保留し、解除前に呼び出し元へ戻り、状態を読めることを確かめた。反映待ちはコントローラーの完了番号と停止タスク、バックグラウンド作業はタスクの終了で判断する。待ち合わせの上限はハング検出用。処理速度の合否には使わない。

## 条件との対応

| 条件 | テストと確認結果 | 残る確認・制約 |
| --- | --- | --- |
| 1 起動 | `ColdStart` で保存済みデータの有無と明示的な読み込み後に機器の生成0件 | 実ファイルの一覧取得は下記で確認。WPF 起動操作は対象外 |
| 2 新規経路 | `NewRoutes` で全マスが初期ミュート、両出力が全サンプル0、解除後は指定先だけに届く | 実機 |
| 3 ミュート | `MuteLayers` で8通りと解除後の50%を照合。`MuteAnnouncement` でマス自身と行・列の理由を区別 | ナレーターでの実際の発話 |
| 4 ロック | `LockedCell`、`VolumeAutomation` で直接変更、キー、100%復帰、支援機能経由の変更を防ぎ、消音、試聴、停止は可能 | 実マウスのドラッグ |
| 5 状態 | `CheckSendCheck` で耳を継続したまま送信を開始・停止・再開。停止完了時に仮想マイクの残音なし | 実時間の停止遅延 |
| 6 喪失・失敗 | `NoAutomaticReplacement` で同名アプリと仮想マイクを再開せず、他経路は継続。選び直し後に再開 | 実際の抜去、OS の通知 |
| 7 割り当て | `Reassign` で3状態と既存・喪失・空きの9通り。行と列の消音、保存音量、解除後の出力を照合 | 実機 |
| 8 開始・停止の重なり | `StopDuringStart`、`PendingRestart` で取得とエンジンの開始を別々に保留。編集の保持、停止、停止中の再開と取り消しを確認 | OS 内での待ち |
| 9 連続変更 | `LatestVolume` で1,000回変更し、最終75%と出力 +0.1875、反映処理3回以内を確認 | 3回は保留中の処理・最新の目標・残った通知を数えた試験上の目安。仕様には回数の上限なし |
| 10 合成失敗 | `EngineRecovery` で処理中の例外と、停止通知を保留して待ち時間を0にした実際の時間切れを発生。全停止後、新しい部品でのみ再開 | 実時間の障害 |
| 11 保存・読み込み | `LoadWhileSending` で全保存項目、フォルダーとプロセスIDの除外、送信停止、アプリと不在機器の未割り当てを確認 | 実ファイルの復旧は下記で確認。普段の保存先は対象外 |
| 12 破損 | `BadFile` で不正なJSON、−5、205、102%を拒否。元データを残して空に戻る | 実ファイルでは下記の2種類を確認 |
| 13 保存失敗 | `FailedSave` で書き込み・置換に相当する2種類の例外後も旧データ、操作状態、出力を保持 | 実ファイルでは下記の置換拒否と書き込み中の強制終了を確認 |
| 14 追加制限 | `UniqueTargets`、`OverlayCapacity` で重複、耳の2列目、同名アプリの起動時刻、17行目・9列目を確認。`UnsupportedApps` でアプリ非対応時の案内、マイク選択、アプリの直接追加の拒否を確認 | 実際の非対応環境 |
| 15 元に戻す | `UndoMuted`、`InvalidateUndo` で行・列の音量とロックを保持し、復元時は消音。追加、選び直し、読み込み後は復元不可 | 無効化の3操作は行で確認 |
| 16 注意 | `WarningsFollowAppRow` で親子と自己返送を警告。アプリ変更時は指定を残し、削除・マイク変更時は解除 | Windows の実プロセスの親子判定 |
| 17 リスニング | `ListenAgainstIndependentEngine` で通常経路、マス、列を切り替え、各種ミュートと音量を変更。耳は参照エンジンと一致、仮想マイクはビット単位で一致 | 切り替え後の計画適用1回と全ブロックの出力を確認。ブロック間に発行されて一度も合成されなかった計画は観測外 |
| 18 解除 | `EndListening` で対象と耳の削除・喪失、全停止、読み込み、再開、停止中と耳なしでの操作を確認 | 実機 |
| 19 メーター | `FirstReading`、`SlidingPeak`、`ClippingWindow`、`PeakReadAndReregister`、`RemoveDuringPoll`、`ListenAgainstIndependentEngine`。境界、非有限値、初回、0.5秒更新、1秒窓、監視遅延、20 dB/秒、2秒の音割れ、自動調整、読後と再登録時の0、監視中の解除を確認 | 解除は監視が取得状態を読む途中で実施。ピーク関数内部の命令単位の競合は未確認 |
| 20 遅い一覧・ファイル | `StaleCatalog`、`EditWhileCatalogBlocked`、`StalePreset` で保留中に更新、表の変更、別の読み込み、全停止。古い結果を破棄 | ファイルの保留は読み込みで確認 |
| 21 反映前に再開 | `RestartWithoutOldRoutes` でミュートと削除を保留中に行い、再開直後から旧・新キューとも全サンプル0。解除後は残った音源だけ届く | 実機 |
| 22 送信停止中の選び直し | `ReassignWhileDetaching` で切り離し中に行がミュートされ、新しい負の信号が旧出力へ届かず、再送信後も解除まで無音 | 実機 |
| 23 停止例外 | `StopFailures` の20通りで取得2件、出力、合成の単独・複合障害、取得キューの停止失敗、全員への停止要求と警告を確認 | 合成の例外は偽タイマーの停止通知で発生。実際の時間切れは条件10 |
| 24 強い自動調整 | `ListenAgainstIndependentEngine` で +4 から −0.125 へ切り替え。調整中の表示と条件17と同じ出力比較に合格 | 条件17と同じ |
| 25 選択位置 | `KeyboardJourney`、`ReselectColumnAndClose` で空から連続追加、移動、行・列の選び直し、削除後の次・前・角への移動を確認 | コントローラー上の選択位置。実際のキーボードフォーカスは手動 |
| 26 追加・設定 | `StopWithOverlay`、`OverlayKeys`、`OverlayCapacity`、`ReselectColumnAndClose`、`ErrorClosesOverlay` で3状態、停止と経路、キー制限、上限、エラー復帰を確認。`RefreshMissingChoice` で更新後の選択維持と次の候補への移動、`RefreshLastChoice` で音源・送り先とも最後の候補が消えたら前の［追加］、選べる候補がなくなれば［閉じる］への移動を確認 | 実ウィンドウの重なり、すべてのTab順は手動 |

## 一時フォルダーでの保存と復旧（条件1、11〜13）

[#59](https://github.com/harmowood/hw-sound-mix-transfer/issues/59) の[追加テスト](../../tests/HwSoundMix.M3.Acceptance.Tests/PresetFileTests.cs)は、テストごとに一時フォルダーを作り、実際の `LocalFilePresetStore` を使う。終了時にフォルダーごと削除する。取得、出力、録音には試験用の部品を使う。

2026-12-29、Windows 11（ビルド26300）、.NET SDK 10.0.405、基準コミット `6762433` にレビュー対応を加えて検証した。PATH から `dotnet` を外し、強制終了のテストだけを20回連続で実行してすべて合格した。追加6件を含む全670件も3回連続で合格した（各36〜53秒）。同じWindows環境で `dotnet test HwSoundMix.Linux.slnf --no-build` も650件すべて合格した。Linux上での実行と電源断時の復旧は未確認。

| テスト | 確認したこと |
| --- | --- |
| `ReadersSeeOnlyCompleteVersions` | 2種類の設定を交互に保存し、並行読み取り中に1回以上の置換が成功し、読んだ内容が常にどちらかの全文と一致。Windows で読み取り中に置換を拒否された場合は前の全文が残る |
| `WindowsDeniedReplaceKeepsLiveSettings`（Windows のみ） | ファイルを開いて置換を拒否させると通知が出て、設定と送信を維持。元のファイルはバイト単位で一致 |
| `InterruptedWriteRestoresPreviousPreset` | 親が元の設定を保存し、子が音量を変更して空白を16 MiB加えた設定だけを繰り返し保存。別名ファイルが0バイト超・16 MiB未満の時点で子だけを強制終了し、終了後も書きかけで元の設定が全バイト一致することを確認。置換が先に完了した場合は新版の全文を照合して再試行（最大3回の試行）。新しいコントローラーで元の音量75%、ミュート解除、ロックを復元 |
| `CorruptFileStopsAllAndPreservesBytes`（2件） | 送信中に途切れたJSON、ミュート欠落を読み込むと取得・出力・録音が停止。空の表と通知を確認し、破損ファイルはバイト単位で一致 |
| `ExistingPresetStartsSilent` | 保存済みの設定を一覧に表示し、明示的に読み込んだ後も取得元と送り先の生成が0件 |

## 見つけて直した不具合

- **条件14**　アプリ非対応時は一覧での選択に加えて、直接の追加も拒否する解釈に決めた（2026-12-28、Claude Code）。以前は `AddAppSource` が成功していたが、修正後は `UnsupportedApps` に合格した。
- **条件26**　一覧の更新で選択中のマイク2が消えると、次のマイク3ではなく先頭のマイク1へ戻っていた。修正後は `RefreshMissingChoice` でマイク3へ移ることを確認した。

## 意図的な不具合の検出

初回の検証（基準コミット `38efd8f`）で1種類ずつ本体に入れて該当テストだけを実行し、毎回元のバイト列に戻した。`git diff -- src` で当時残った変更はテスト用の `InternalsVisibleTo` 3行だけだった。

| 変更 | 失敗したテスト |
| --- | --- |
| 新しいマスの初期ミュートを解除 | `NewRoutes` |
| 0%以外ではロックを無視 | `LockedCell`（50%のはずが180%） |
| バーの下降を10 dB/秒に変更 | `SlidingPeak`（−7.98 dBのはずが約−3.99 dB） |
| リスニング中に耳の列ミュートを無視 | `ListenAgainstIndependentEngine` の通常・強い自動調整の両方 |
| プリセットのロックを常に解除して保存 | `LoadWhileSending` の機器あり・なしの両方 |

## 本人の確認が残る範囲

[手動の確認27〜31](m3-ui.md#確認条件)は未実施。マウスと日本語入力を含むキーボード操作、1分間の負荷と音飛び、拡大・配色・停止ボタンの表示、ナレーター、説明なしでの経路作成を Windows で確認する。M1合格後の実マイク・実アプリ・仮想マイクと、2本の仮想マイクを使う相互送信も未確認。
