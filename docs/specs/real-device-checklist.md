# 実機・VM 確認の通し手順書（2027-01-07 以降）

[開発計画](../development-plan.md) · [M4 録音受け入れ手順](m4-recording-acceptance-test.md) · [M3 画面受け入れ](m3-ui-acceptance-test.md) · [M3 停止・復旧受け入れ](m3-stop-recovery-acceptance-test.md) · [M2 漏れ測定](m2-leak-test.md) · [Issue #109](https://github.com/harmowood/hw-sound-mix-transfer/issues/109)

機器なしテスト・CI・別会社レビューが完了し、本人による操作・実機確認待ちとなっている Issue を、同じ環境・同じ起動回でまとめて消化できるよう 4 つのセッションに整理した通し手順書。

## 対象 Issue 一覧

| Issue | 段階 | 内容 | 実施セッション |
| --- | --- | --- | --- |
| [#54](https://github.com/harmowood/hw-sound-mix-transfer/issues/54) | M3 | 見本モードでの操作画面・停止・復旧（条件 17・18・27〜29・31） | セッション 0 |
| [#93](https://github.com/harmowood/hw-sound-mix-transfer/issues/93) | M3 | モニター列の左端固定・削除不可・色分け・用語・ツールチップ | セッション 0（実機器操作は 2） |
| [#58](https://github.com/harmowood/hw-sound-mix-transfer/issues/58) | M2 | 仮想マイク 2 本同時の独立動作・片側停止時の継続 | セッション 1 |
| [#92](https://github.com/harmowood/hw-sound-mix-transfer/issues/92) | M3 | 受け手録音終了時の表示・自動再開なし・［再接続待ち］・列ミュート維持 | セッション 1 |
| [#56](https://github.com/harmowood/hw-sound-mix-transfer/issues/56) | M3 | 実機での操作画面と停止・復旧（12/31 VM 1ch 確認の残り） | セッション 1・2 |
| [#14](https://github.com/harmowood/hw-sound-mix-transfer/issues/14) | M2 | 相互転送の実機録音・選択外音の漏れ確認・許容値確定 | セッション 2 |
| [#32](https://github.com/harmowood/hw-sound-mix-transfer/issues/32) | M2 | 物理マイク・実アプリ取得・USB 抜去時の個別停止 | セッション 2 |
| [#36](https://github.com/harmowood/hw-sound-mix-transfer/issues/36) | M2 | 取得・合成・出力の実機疎通 | セッション 2 |
| [#89](https://github.com/harmowood/hw-sound-mix-transfer/issues/89) | M3 | 非同期診断ログ（`%LocalAppData%\HwSoundMix\logs\diagnostics.log`）出力確認 | セッション 2 |
| [#17](https://github.com/harmowood/hw-sound-mix-transfer/issues/17) | M4 | 2 → 3 → 5 アプリ＋物理マイク 1 本の段階実測・通話前確認 | セッション 2 |
| [#18](https://github.com/harmowood/hw-sound-mix-transfer/issues/18) | M4 | 15 分連続録音・同期音ずれ・回り込み・停止条件 21・OBS 二重録音比較 | セッション 3 |
| [#100](https://github.com/harmowood/hw-sound-mix-transfer/issues/100) | M1〜M3 | 15 分連続運転時のあふれ（`OVERRUN`）実ログ・容量確認・B 案トリガー判断 | セッション 3 |

※ [#54](https://github.com/harmowood/hw-sound-mix-transfer/issues/54) のナレーター読み上げ（条件 30）は本人の確認方針により今回対象外。[#87](https://github.com/harmowood/hw-sound-mix-transfer/issues/87)（仮想スピーカー）は将来候補のため対象外。

---

## セッション 0：今すぐ（マイク／スピーカー不要）

```powershell
dotnet run --project src/HwSoundMix.App -- --demo
```

- [ ] **#54 / 条件 27**：マウスだけ／キーボードだけで、音源・送り先の追加〜音量・ミュート〜停止まで操作できる
- [ ] **#54 / 条件 28**：1 分間連続操作しても音飛び表示が増えない
- [ ] **#54 / 条件 29**：ライト・ダーク・OS ハイコントラスト・拡大 200% で文字と停止ボタンが読める（ダーク／ライト切替が 1 回目で反映されることも確認）
- [ ] **#54 / 条件 31**：説明なしで経路を作れる
- [ ] **#54 / 条件 17**：停止途中表示、送信停止と耳のミュートの違い、再開操作が分かる
- [ ] **#54 / 条件 18**：他作業がないときにスリープ／休止から復帰し、自動で送信を開始しないことを確認
- [ ] **#93**：モニター出力列が左端固定で削除不可・青系色分けされ、用語・補足文・長い列名のツールチップが見やすい
- [ ] **#18（画面見た目のみ）**：［録音を開始］／［録音を停止］の 2 ボタン、設定画面の保存先フォルダ欄、OBS 二重録音注意文の表示を確認

詳細：[m3-ui-acceptance-test.md](m3-ui-acceptance-test.md) · [m3-stop-recovery-acceptance-test.md](m3-stop-recovery-acceptance-test.md)

---

## セッション 1：検証用 VM（`hw-test-win11` / スナップショット復元可能環境）

環境変更（導入・更新・Driver Verifier・復元）は本人が了承した検証用 VM だけに限定し、普段の PC にはドライバーを導入しない。開始前にスナップショット名と復元手順（1 本版へ戻す手順を含む）を確認する。

- [ ] **#58 条件 18（VM 導入・切り替え・検証 — 復元は本セッション最後）**
  - [ ] 1 本だけの版からの切り替え
  - [ ] OS 再起動
  - [ ] スリープ復帰
  - [ ] 標準設定の Driver Verifier
  - [ ] 上記すべての段階で番号の対応が変わらず、[M1 条件 16](m1-mic-interface.md#検証環境で確認するもの) に合格する
- [ ] **#58 条件 19（2 本版 VM での 2 列同時運用）**
  - [ ] アプリの 2 列に別々の合成音を割り当て、2 つの録音アプリで受けて選んだ音だけが届く（混線なし）
  - [ ] 片方の列だけを停止しても、もう片方の列が継続する
  - [ ] 両停止後に古い音が再送されない
- [ ] **#92（受け手録音終了と［再接続待ち］）**
  - [ ] 受け手の録音終了時に、機器取り外しではなく「録音終了」等の区別表示になり、自動再開しないことを確認
  - [ ] ［再接続待ち］1 クリックで同じ仮想マイクの次の録音を待機し、再録音時に列ミュート設定が維持されることを確認
- [ ] **#56（VM 範囲）**：上記操作中の画面状態・停止・再開に違和感がないことを確認
- [ ] **#58 条件 18 仕上げ（セッション 1 最後：1 本版への復元）**
  - [ ] 2 本版を削除して 1 本だけの版へ戻す
  - [ ] 番号の対応が変わらず、[M1 条件 16](m1-mic-interface.md#検証環境で確認するもの) に再合格する

詳細：[m2-second-virtual-mic.md](m2-second-virtual-mic.md) · [m3-stop-recovery.md](m3-stop-recovery.md)

---

## セッション 2：通常 PC 実機（短時間：物理マイク・実アプリ・診断ログ）

- [ ] **#32・#36・#56（取得・出力・抜去・停止復旧）**
  - [ ] 物理マイクと実アプリ（通話アプリ・ブラウザ等）の音を取得し、モニター出力と音量を調整できる
  - [ ] USB ヘッドホン／マイクを抜いたとき、その経路だけが停止し他機器へ勝手に切り替わらない
  - [ ] 音源アプリを閉じて再度開いたとき、自動で再接続しない
  - [ ] Windows の既定再生機器を切り替えても、選択中の機器が勝手に変わらない
  - [ ] スリープ復帰後に自動送信を開始しない
  - [ ] 停止許容時間と、異常終了を含む出力別の停止時間・旧音再送がないことを確認・記録する
- [ ] **#14（相互転送・漏れ、合成音のみ使用）**
  - [ ] 合成音だけを使い、選択外の第 4 音が混入していないことを確認する
  - [ ] 送り先別に録音し、スペクトル・ピーク・漏れ・遅延・欠落を測定して許容値を確定する
- [ ] **#89（非同期診断ログ）**：抜去や失敗を発生させた後に `%LocalAppData%\HwSoundMix\logs\diagnostics.log` へ原因が記録され、通常停止・復旧に影響しないことを確認（ログ本体は公開・添付しない）
- [ ] **#17（2 → 3 → 5 アプリ段階実測）**
  - [ ] 2 アプリ＋物理マイク → 3 アプリ＋物理マイク → 5 アプリ＋物理マイクの各段階で、CPU 使用率・遅延・欠落を記録する
  - [ ] バックグラウンド継続・同時発話（音割れなし）・1 アプリ終了時の非影響を確認する
  - [ ] 実通話テストを行う前に、利用条件（各サービスの規約）と参加者の明示的な同意を確認・記録する

詳細：[m2-leak-test.md](m2-leak-test.md) · [m4-five-apps.md](m4-five-apps.md) · [m3-output-acceptance-test.md](m3-output-acceptance-test.md)

---

## セッション 3：実機 15 分連続運転（#18 ＋ #100 を同時実施）

1. **ビルドとテスト素材生成**（リポジトリのルートで実行、保存先はリポジトリ外）：
   ```powershell
   dotnet build HwSoundMix.slnx
   $fixtures = Read-Host '素材 WAV の保存先フォルダ'
   dotnet run --no-build --project src/HwSoundMix.TestTone.Cli -- generate-recording --out "$fixtures\src1_500hz.wav" --freq 500
   dotnet run --no-build --project src/HwSoundMix.TestTone.Cli -- generate-recording --out "$fixtures\src2_700hz.wav" --freq 700
   dotnet run --no-build --project src/HwSoundMix.TestTone.Cli -- generate-recording --out "$fixtures\src3_1100hz.wav" --freq 1100
   ```
2. **#18 録音と検査**：[m4-recording-acceptance-test.md](m4-recording-acceptance-test.md) の手順で 15 分録音を実行し、`hwtone check-recording` で同期ずれ・欠番・1 本除外の回り込みを計測する。
   - [ ] 15 分録音完了後、完了マーカーがあり `.wav.part` が残っていない
   - [ ] 同期ずれ（`endSample - startSample` の差を含む）・欠番・単独音切れ・CPU・入出力遅延を記録し、許容値を確定する
   - [ ] 1 本除外の回り込み検査：`excludedSourceDbfs` が有効で、`LEAK` / `SUM_LEAK` を確認する（**物理マイクに約 −65 dBFS RMS 以上の全帯域雑音があると、漏れがなくても 900 窓最大値が −96 dBFS を超え得るため、`LEAK` 時は無音時の雑音レベルと音切れの有無も必ず確認する**）
   - [ ] 停止条件 21：［録音を停止］で送信・耳が継続し、［すべて停止］で全停止する
   - [ ] OBS 二重録音比較：デスクトップ音声有効／無効／別トラックの 3 条件を比較し、採用設定を記録する
3. **#100 あふれ・ログ確認（上記と同時）**
   - [ ] 15 分連続運転時のあふれ（`OVERRUN`）有無、実発生時は診断ログの記録内容とサイズ上限挙動（60 秒集約周期・512 KiB で 1 世代退避。[実アプリのあふれ記録](m2-second-virtual-mic.md#実アプリのあふれ記録)）を確認する
   - [ ] [あふれの合否と測定](m2-second-virtual-mic.md#あふれの合否と測定) の **ドライバー B 案調査条件 4 点** を判定する：
     - [ ] Verifier なしの実機 15 分で 2 回以上
     - [ ] 1 回の観測で 960 フレーム超
     - [ ] 継続側上限の再現性ある超過
     - [ ] 録音から上書きが疑われる異常

---

## 公開記録・Issue 報告前のプライバシー確認

- [ ] 記録は匿名の番号・条件・測定値・合否だけにした
- [ ] WAV、OBS 録画、完了マーカー、設定ファイル、診断ログ、端末画面、コマンド履歴を添付していない
- [ ] ユーザー名、メール、音源・機器の表示名、プロセスや機器の ID、絶対パス、親フォルダ名を除いた
- [ ] 未測定と 0 を区別し、機器なしの結果と実機値を分けた
