# HW Sound Mix & Transfer 開発計画

[日本語](../README.md) · [English](../README.en.md) · [作業手順](../AGENTS.md) · [AIの役割分担](ai-roles.md)

**現在地（2027-01-02）**　M0〜M4のAI実装・別会社レビュー・CI検証は完了し、残りは本人による操作・実機／VM確認である。確認項目は[実機・VM確認の通し手順書](specs/real-device-checklist.md)に4セッションへ整理し、15分録音テスト素材を生成する `hwtone generate-recording` と、M3 `Cond11` で一時不安定だった `WaitForReconcileIdle` の登録完了待ち修正（#109）を追加した。M4の5アプリ対応（#17）は、6音源×6出力の[機器を使わない確認条件1〜5](specs/m4-five-apps.md#機器なしの確認結果)に合格した。実機での2→3→5アプリの段階実測は未実施。全体と音源別の録音（#18）は、[録音コア](specs/m4-recording.md#録音コアの確認結果)、[アプリの制御への統合](specs/m4-recording.md#アプリとの統合の確認結果)、[録音の画面](specs/m4-recording.md#録音画面の確認結果)を実装し、機器を使わないテストに合格した。[独立した受け入れテスト（条件1〜7）](specs/m4-recording-acceptance-test.md)に合格し、録音の解析コマンドを追加した。実機での15分測定と停止・二重録音の確認は2027-01-07以降に本人が行う。仮想マイクの受け手の録音終了を機器の取り外しと区別し、［再接続待ち］を追加した（#92）。実機・VMでの操作確認は未実施。仮想マイク2本の送信ツール、ドライバー、アプリ対応（#58）を実装し、検証用VMでの実測を残している。M0のテスト音プログラムを実装し、WindowsとLinuxで検証した。GitHub ActionsのWindows環境で、SysVADとsimpleaudiosampleのビルドも確認した。仮想マイクのドライバー（[#9](https://github.com/harmowood/hw-sound-mix-transfer/issues/9)）を実装し、同じ環境で[導入、テスト音の送信と録音、送信側の強制終了、仕様外の要求、削除](specs/m0-driver-environment.md#github-actionsでの導入と録音)を確かめた。仮想マイクの土台には、公式サンプルのsimpleaudiosampleを取り込むと決めた。検証環境（[#6](https://github.com/harmowood/hw-sound-mix-transfer/issues/6)）はVirtualBox 7.2.24（Windows 11 Enterprise Evaluation Build 26300・x64）で用意し、スナップショット復元まで完了した（[#6](https://github.com/harmowood/hw-sound-mix-transfer/issues/6)完了）。[受け渡し仕様](specs/m1-mic-interface.md)と、テスト音の送信プログラム（[#10](https://github.com/harmowood/hw-sound-mix-transfer/issues/10)）を追加し、この仮想マシン検証環境で仮想マイクの導入・OS再起動後の確認・アンインストールと元マイク復元・条件16〜21・23を確認してM1の受け入れ確認（[#12](https://github.com/harmowood/hw-sound-mix-transfer/issues/12)）を完了した。ただしVirtualBox NEM環境ではUTC時計のドリフトと `OVERRUN (480)` が起きるため条件18の自動判定は不安定であり、QPC補正推定値（`tailQpc=23ms` / `tailExitQpc=-1ms`）とネイティブHyper-V上のGitHub Actions全合格を区別して記録している。M2では機器を使わずに[相互転送の漏れと欠落](specs/m2-leak-test.md)を測定し、機器を使わない[取得から出力までの受け入れテスト](specs/m2-acceptance-test.md)に合格した。M3は[操作画面の設計](specs/m3-ui.md)をまとめ、WPFの画面（[#15](https://github.com/harmowood/hw-sound-mix-transfer/issues/15)）を実装し、見本モードと機器を使わない自動テストで確かめた。機器を使わない[操作画面の受け入れテスト](specs/m3-ui-acceptance-test.md)に合格した。通常起動で再生機器と仮想マイクへ送る処理を実装し、[出力の受け入れテスト](specs/m3-output-acceptance-test.md)の機器なし・Windows画面の条件に合格した。残りは設計の[手動の確認（27〜31）](specs/m3-ui.md#確認条件)と、実際のマイク、アプリ、仮想マイクでの確認（[#56](https://github.com/harmowood/hw-sound-mix-transfer/issues/56)）。[停止と復旧の受け入れテスト](specs/m3-stop-recovery-acceptance-test.md)は追加128件が5回連続で合格し、条件6で残っていた登録IDごとの取り外しも確認した。手動・実機の17〜21は未確認。作業ごとの担当と進捗は[Issue](https://github.com/harmowood/hw-sound-mix-transfer/issues)で管理する。

## 利用者と範囲

開発の知識がなくても、Windowsでアプリ名を選んで音を受け渡せるようにする。最初は個人用の試作。通話の中継、配信と手元で異なるミックス、編集用の音源別録音を対象とする。

応用例は、契約中の音声会話アプリ5つと本人のマイクを使う座談会。音の受け渡しをPC内で行い、AIサービスの従量課金API、アカウント操作、回答生成、外部サーバーをミキサーの必須機能にしない。各アプリ自体の通信や課金、入力制限、利用条件は別に確認する。

## 設計方針

| 担当 | 採用技術 | 境界 |
| --- | --- | --- |
| 操作画面 | C#・WPF | 音源選択、経路表、メーター、停止、設定保存。画面更新と音声処理を分離する |
| ミキサー | C#・.NET・WASAPI | 音声取得、形式変換、音量、合成、録音。画面なしでもテストできるようにする |
| 仮想マイク | C++・WDK | 受け取った音声をWindowsの録音デバイスに供給する。経路やユーザー設定は保持しない |

1. 物理入力とアプリごとの再生音を取得する。[プロセス別ループバック](https://learn.microsoft.com/en-us/samples/microsoft/windows-classic-samples/applicationloopbackaudio-sample/)のOS要件と子プロセスの扱いを確認する。ブラウザのタブごとの分離は保証しない。
2. フレーム形式をそろえ、送り先ごとに有効な音源だけを加算する。自己返送は初期状態でオフ。新規経路は無音。録音やモニターの出力を再び取り込まない。
3. 各ミックスを独立した出力に渡す。まず自作の仮想マイクを試す。通常のPCで署名や安定性に問題があれば、同じ出力境界から既存の仮想デバイスへ送る方法を検討する。外部ドライバーの入手・費用・同梱条件は別途調べる。

## マイルストーン

下記は予定。各項目の番号は対応するIssueで、チェックはIssueを完了するときに検証結果を添えて更新する。担当は第1候補を示す。交代の順序とレビューの規則は[AIの役割分担](ai-roles.md)に従う。

| 段階 | 設計 | 実装 | 受け入れテスト | レビュー | 本人が行うこと | 次へ進む条件 |
| --- | --- | --- | --- | --- | --- | --- |
| M0 環境 | Claude Code | Codex（テスト音はAntigravityと比較） | Antigravity（テスト音はClaude Code） | Claude Code | 検証環境の用意 | 記録した手順でビルドを再現できる |
| M1 仮想マイク | Claude Code | Codex | Antigravity | Claude Code | 導入の了承、録音、削除 | 録音・異常終了・復元の全項目に合格 |
| M2 相互転送 | Claude Code | Codex | Antigravity | Claude Code | 録音と漏れの確認 | 選択外の音が混入しない |
| M3 画面・復旧 | Claude Code | 画面はAntigravity、停止・復旧はCodex | 画面はCodex、停止・復旧はAntigravity | Claude Code | 操作の確認 | 緊急停止と機器喪失の試験に合格 |
| M4 5アプリ・録音 | Claude Code | Codex | Antigravity | Claude Code | 参加者の同意、15分間の実測 | ずれ・音切れなどが決めた許容値内 |

M1に合格するか、既存の仮想デバイスを使う案への切り替えを決めるまで、M3以降の実装に着手しない。設計は先に進めてよい。例外として、画面（[#15](https://github.com/harmowood/hw-sound-mix-transfer/issues/15)）と停止・復旧（[#16](https://github.com/harmowood/hw-sound-mix-transfer/issues/16)）の実装は先に進めてよい（2026-12-28 本人の決定）。合成音と仮の部品で作って検査し、実際のマイク、アプリ、仮想マイクでの確認は残す。M1の合格条件は変えない。M2の合成処理はドライバーに依存しないため、M1と並行して進めてよい。

### M0　再現可能な開発環境

- [ ] 検証用Windowsの版、CPUアーキテクチャ、Visual Studio、.NET SDK、Windows SDK、[WDK](https://learn.microsoft.com/en-us/windows-hardware/drivers/download-the-wdk)の組み合わせを決め、実際に試したビルド手順を記録する。採用候補、公式の条件、GitHub Actionsでのビルド結果は[M0 ドライバー開発環境](specs/m0-driver-environment.md)にまとめた。検証用Windowsの版は未定。[#5](https://github.com/harmowood/hw-sound-mix-transfer/issues/5)、[#6](https://github.com/harmowood/hw-sound-mix-transfer/issues/6)
- [x] 開発用PCと復元可能なドライバーテスト環境を分ける。テスト前の録音デバイス一覧と復元方法を記録する。VMware向け手順は[VMware検証環境の導入手順](specs/m0-vm-setup.md)、記録項目とドライバーを戻す順序は[M0 ドライバー開発環境](specs/m0-driver-environment.md)に従う。2026-12-30にVirtualBox 7.2.24（Windows 11 Enterprise Evaluation Build 26300・x64）で検証環境を構築し、スナップショット復元テストを完了した。[#6](https://github.com/harmowood/hw-sound-mix-transfer/issues/6)（完了）
- [x] 仮想マイクの土台にするコードとライセンスの条件を決める。[simpleaudiosampleを取り込み、SysVADは参考にとどめる](specs/m0-driver-source.md)。ドライバーのフォルダーは[MS-PL](https://github.com/microsoft/Windows-driver-samples/blob/main/LICENSE)にする。[#7](https://github.com/harmowood/hw-sound-mix-transfer/issues/7)
- [x] [テスト音プログラムの仕様](specs/m0-test-tone.md)に従い、生成・判定プログラムをC#で作る。M1の440 Hz・無音・880 Hzを生成し、録音したWAVの順序・長さ・周波数、欠落、停止後の再送を判定する。[#4](https://github.com/harmowood/hw-sound-mix-transfer/issues/4)

#### M0テスト音プログラムの再現手順

.NET SDK 10.0.405を使用し、`global.json` で固定した。リポジトリのルートから実行する。`recordings/` はコミットの対象外。LinuxではWPF画面を除いた `HwSoundMix.Linux.slnf` を使う（`dotnet build HwSoundMix.Linux.slnf`、`dotnet test HwSoundMix.Linux.slnf`）。

```text
dotnet build
dotnet test
mkdir recordings
dotnet run --project src/HwSoundMix.TestTone.Cli -- generate --out recordings/tone.wav
dotnet run --project src/HwSoundMix.TestTone.Cli -- analyze recordings/tone.wav --json
```

開発中の操作画面を機器なしで見本モード起動する場合（Windowsだけ）：

```text
dotnet run --project src/HwSoundMix.App -- --demo
```

テストには[MSTest.TestFramework 4.5.3](https://www.nuget.org/packages/MSTest.TestFramework/4.5.3)、[MSTest.TestAdapter 4.5.3](https://www.nuget.org/packages/MSTest.TestAdapter/4.5.3)、[Microsoft.NET.Test.Sdk 18.13.0](https://www.nuget.org/packages/Microsoft.NET.Test.Sdk/18.13.0)を使う。いずれもパッケージのライセンス表記は[MIT](https://licenses.nuget.org/MIT)。

- **実装の選定**　CodexとAntigravityの実装を、Claude Codeが作った共通の86条件で比べた。どちらも全条件に合格し、コードが短いCodex版を本人が採用した。
- **採用後の修正**　オプションを順不同で指定できるようにし、`--json` なしでも測定値を表示した。この修正に対する別の会社のツールのレビューは行っていない。
- **検証**　Windows Server 2025とUbuntu 24.04で、仕様の全29条件を含む60件のテストに合格した。生成したWAVの判定は終了コード0。`Test` ワークフローがプルリクエストごとに同じ検査を行う。
- **未確認**　実機で録音したWAVの判定。

### M1　仮想マイク1本を通す

- [x] C#の小さな送信プログラムとC++側で、サンプル形式、バッファ長、無音時と切断時の挙動を合意する。[受け渡し仕様](specs/m1-mic-interface.md)に、48 kHz、モノラル、16ビットPCMとしてまとめた。[#8](https://github.com/harmowood/hw-sound-mix-transfer/issues/8)
- [x] 例として440 Hzの音1秒、無音1秒、880 Hzの音1秒を低い音量で送る。VirtualBox検証環境（Windows 11 Build 26300・NEM・`7ab70e5` Release x64）およびGitHub Actions（Windows Server 2025）で順序・長さ・周波数・無音を確認した。条件18の強制終了はQPC補正推定で `tailQpc=23ms` / `tailExitQpc=-1ms`（VirtualBox NEMのUTC時計ドリフトと `OVERRUN (480)` により自動判定は不安定）。[#9](https://github.com/harmowood/hw-sound-mix-transfer/issues/9)、[#10](https://github.com/harmowood/hw-sound-mix-transfer/issues/10)、[#12](https://github.com/harmowood/hw-sound-mix-transfer/issues/12)（完了）
- [x] 送信側の異常終了、再接続、OS再起動、ドライバー削除を試す。元の機器での3秒録音（`144,000` frames）までVirtualBox検証環境で確認し、テスト署名解除・証明書・パッケージ残存0件を確認した。手順は[M1の受け入れテスト](specs/m1-acceptance-test.md)。条件22・24（Driver Verifier）はGitHub Actionsの自動検証で合格済み。物理マイク・スリープ復帰は#56等で別途確認する。[#11](https://github.com/harmowood/hw-sound-mix-transfer/issues/11)、[#12](https://github.com/harmowood/hw-sound-mix-transfer/issues/12)（完了）

仮想マイクの表示だけでは合格にしない。M1で失敗したら、送信・ドライバー・録音先のどこで途切れたかを記録し、既存デバイスを使う案と比較する。

#### M1送信プログラムの再現手順

M0と同じ.NET SDKで、リポジトリのルートから実行する。ドライバーのないWindowsとWindows以外では、最後のコマンドが `NO_DEVICE`（終了コード3）を返す。

```text
dotnet build
dotnet test
dotnet run --no-build --project src/HwSoundMix.MicSend.Cli -- --delay 3 --wait 60 --repeat 1 --json
```

### M2　2アプリの相互転送

- [ ] A、B、本人のマイクの代わりに区別できる3音を使う。A向けはBと本人、B向けはAと本人、全体は3音すべて。選択外の第4音が混入しないことを確認する。設計は[送り先ごとのミックス](specs/m2-mixer.md)にまとめ、機器につながない部品と単体テストを実装した。[#13](https://github.com/harmowood/hw-sound-mix-transfer/issues/13)、[#14](https://github.com/harmowood/hw-sound-mix-transfer/issues/14)
- [ ] 無効経路の寄与がゼロであることを検査し、合成出力のWAVでスペクトル、ピーク、漏れ、遅延、欠落を測った。[測定方法、実測値と許容値の案](specs/m2-leak-test.md)をまとめた。本人による実機録音と漏れの確認、許容値の確定が残る。[#14](https://github.com/harmowood/hw-sound-mix-transfer/issues/14)
- [ ] ミュート、音量変更、複数音源の同時ピーク、入力形式の違いでクリッピングや古いバッファの再生がないか確認する。[#13](https://github.com/harmowood/hw-sound-mix-transfer/issues/13)
- [ ] 物理マイクと、選んだアプリの再生音を取り込み、待ち行列へ渡す。選んでいない音を取り込まず、機器やアプリが失われたら止める。設計は[音の取得](specs/m2-capture.md)にまとめ、部品と単体テストを実装し、合成音で確認した。機器を使わない[受け入れテスト](specs/m2-acceptance-test.md)にも合格した。実際のマイクとアプリでの確認は未着手。[#32](https://github.com/harmowood/hw-sound-mix-transfer/issues/32)
- [ ] 取得した音を10 msごとに合成し、送り先ごとの出力へ渡す。1つの音源や出力が止まっても、ほかの経路を止めない。設計は[取得、合成、送り出しをつなぐ](specs/m2-engine.md)にまとめ、部品と単体テストを実装し、合成音で確認した。機器を使わない[受け入れテスト](specs/m2-acceptance-test.md)にも合格した。実際の出力機器と仮想マイクでの検証は未実施。[#36](https://github.com/harmowood/hw-sound-mix-transfer/issues/36)
- [ ] 2つのアプリへ別々のミックスを送れるよう、仮想マイクを2本にする。設計は[2本目の仮想マイク](specs/m2-second-virtual-mic.md)にまとめた。送信ツール（PR #90）、ドライバー（PR #95）、アプリの2本分の一覧と接続を実装した。検証用VMでの実測は1月7日以降に行う。[#58](https://github.com/harmowood/hw-sound-mix-transfer/issues/58)

### M3　操作画面と復旧

- [ ] 受け手の録音終了を表示し、［再接続待ち］で同じ仮想マイクの次の録音を1回だけ待つ。[再待機の安全条件](specs/m3-stop-recovery.md#仮想マイクの再待機)と画面表示を自動テストで確認した。VMまたは実機で、合成音を使って自動再開しないことと、列ミュートを保った手動再待機を確認する。[#92](https://github.com/harmowood/hw-sound-mix-transfer/issues/92)
  - 2027-01-01、Windows ビルド26300、.NET SDK 10.0.405。仮の出力を使う[復旧テスト](../tests/HwSoundMix.M3.Acceptance.Tests/ReceiverEndedTests.cs)で、終了後の自動再接続は0回、送信中の手動操作で1回。振幅0.25の入力に対し、再待機後の出力は列ミュートなしで0.25、ありで0となり、いずれも期待値と一致した。
- [ ] [モニター出力と仮想マイクへの出力](specs/m3-output.md)を実装し、[機器を使わない確認条件1〜12](specs/m3-output-acceptance-test.md)に合格した。モニター出力と仮想マイクの実機確認が残る。[#55](https://github.com/harmowood/hw-sound-mix-transfer/issues/55)
- [ ] WPFで音源一覧、送り先ごとの音量・ミュート、入力メーター、プリセットを実装。マウスとキーボードで操作を確認する。設計は[操作画面の設計](specs/m3-ui.md)にまとめ、WPFの画面を実装して見本モードと機器を使わない自動テストで確かめた。通常起動で再生機器と仮想マイクへ送る処理を実装し、[出力の受け入れテスト](specs/m3-output-acceptance-test.md)の機器なし・Windows画面の条件に合格した。残りは設計の[手動の確認（27〜31）](specs/m3-ui.md#確認条件)と、実際のマイク、アプリ、仮想マイクでの確認。[#15](https://github.com/harmowood/hw-sound-mix-transfer/issues/15)
- [ ] 送信停止、モニター消音、録音停止を区別する。緊急停止ではすべての送信と録音を止める。元アプリの会話終了は利用者が操作する。[停止と復旧の設計](specs/m3-stop-recovery.md) [#16](https://github.com/harmowood/hw-sound-mix-transfer/issues/16)
- [ ] 同名アプリの再起動、機器の抜去、設定破損時に別の機器へ自動転送しない。復旧後は利用者が再開する。[停止と復旧の設計](specs/m3-stop-recovery.md) [#16](https://github.com/harmowood/hw-sound-mix-transfer/issues/16)

### M4　5アプリと個別録音

- [ ] 2→3→5アプリと物理マイク1本に拡張。各入力の選択、バックグラウンド動作、同時発話を確認する。通話の検証前に中継条件と参加者の同意を確認する。設計は[5アプリと物理マイク1本への拡張](specs/m4-five-apps.md)にまとめ、6音源×6出力の[機器を使わない確認条件1〜5](specs/m4-five-apps.md#機器なしの確認結果)に合格した。実機での段階実測と、通話前の確認が残る。[#17](https://github.com/harmowood/hw-sound-mix-transfer/issues/17)
- [ ] 全体と音源別のWAVを同じ時間軸で記録する。15分間の開始・終了に同期音を入れ、ずれ、音切れ、CPU使用率、遅延を測定する。[#18](https://github.com/harmowood/hw-sound-mix-transfer/issues/18)
- [ ] 編集時に1トラックを除き、他の素材への回り込みを確認する。OBSのデスクトップ音声やアプリの直接再生との二重録音も確認する。[#18](https://github.com/harmowood/hw-sound-mix-transfer/issues/18)

## 配布判断と将来候補

- [テスト署名](https://learn.microsoft.com/en-us/windows-hardware/drivers/install/test-signing)による試作と[一般配布向けの署名手続き](https://learn.microsoft.com/en-us/windows-hardware/drivers/dashboard/get-started-dashboard-submissions)を分ける。個人用でもOSの署名要件は残る。通常設定での導入・削除、依存物の利用条件とライセンス表示が確認できるまで配布可とは扱わない。
- 初期範囲の検証後に、仮想スピーカー、スマホ操作、発話中の自動音量調整、OBS用表示、発言時刻の書き出しを検討する。公開日は未定。
