# M1 仮想マイクの受け入れテストと測定手順

[開発計画](../development-plan.md) · [受け渡し仕様](m1-mic-interface.md) · [テスト音の仕様](m0-test-tone.md) · [ドライバー開発環境](m0-driver-environment.md) · 版 1（2026-12-27）

**状態**　検証環境では未実施。条件16〜21と23は、GitHub Actionsの使い捨て環境（Windows Server 2025）で[自動の試験に合格した](m0-driver-environment.md#github-actionsでの導入と録音)が、この手順の代わりにはしない。仮想マシンなど検証環境の準備（[#6](https://github.com/harmowood/hw-sound-mix-transfer/issues/6)）は本人の判断で先送り中。手順やコマンドの一部は変わる場合がある。[#11](https://github.com/harmowood/hw-sound-mix-transfer/issues/11)で作成し、[#12](https://github.com/harmowood/hw-sound-mix-transfer/issues/12)で実施する。

## 実施前に必ず守ること

### 1. 検証環境だけで行う

- この手順は、**復元できる検証環境（スナップショットを取った仮想マシン、またはディスク全体のバックアップがあるテスト専用PC）だけで実施する**。普段使うPCでは絶対に実行しない。
- 一部の条件は、使い捨ての[GitHub Actions環境](m0-driver-environment.md#github-actionsでの導入と録音)で自動で試せる。再起動を伴う条件には、上の検証環境が要る。
- ドライバーの導入前に、[ドライバー開発環境](m0-driver-environment.md#導入前に残す記録)の記録（Windowsの版・ビルド番号、Secure Boot・BitLocker・メモリ整合性・TESTSIGNINGの状態、BitLocker回復キーの確認、導入前の録音デバイス一覧と既定の機器、復元方法と復元テストの結果）を完了し、本人が導入を了承してから始める。

### 2. 途中で中止する条件

次のいずれかが起きたら、残りの項目は進めずにその場で中止する。Driver Verifierを有効にした後に起動できなくなった場合は、スナップショットを復元するか、セーフモードで `verifier /reset` を実行する。

- OSが停止した（ブルースクリーン、予期しない再起動、起動ループなど）
- Driver Verifier（条件24）で違反が報告された
- 仮想マイク以外のオーディオ機器やWindows全体が不安定になり、操作を続けられない
- 誤って普段使うPCや、バックアップのない環境で作業しかけたと気づいた

中止した場合は、起きた手順の番号、表示されたエラーや症状を（個人情報・端末名・絶対パスを除いて）記録し、下の「元に戻す手順」またはスナップショットの復元を行う。

### 3. 元に戻す手順（緊急時・完了時）

仮想マシンを使っている場合は、導入前のスナップショットへ戻すのが最も確実。手動で戻す場合は、[ドライバー開発環境](m0-driver-environment.md#元に戻す順序)に従い、次の順で進める。

1. 録音アプリと送信プログラム（`hwmicsend`）をすべて終了する。
2. Driver Verifierを有効にしていた場合は、管理者権限のPowerShellで `verifier /reset` を実行する。
3. 仮想マイクのデバイスを削除する（管理者権限のPowerShell）：
   ```powershell
   pnputil /remove-device "<仮想マイクのインスタンスID（未定）>"
   ```
4. `pnputil /enum-drivers` で仮想マイクの `oem番号.inf` を調べ、提供元と元のファイル名が本プロジェクトのもの（未定）であることを確認してから削除する（`/force` は通常使わない）：
   ```powershell
   pnputil /delete-driver oem番号.inf /uninstall
   ```
5. 追加したテスト証明書を、ローカルコンピューターの「信頼されたルート証明機関」と「信頼された発行元」の**両方**から、拇印で特定して削除する。
6. テスト署名を無効にし、OSを再起動する（管理者権限のPowerShell）：
   ```powershell
   bcdedit -set TESTSIGNING OFF
   ```
7. Secure BootとBitLockerを変更していた場合は、導入前の状態に戻す。
8. 画面右下の「Test Mode」表示が消え、録音デバイスの一覧が導入前と一致し、元の機器で録音できることを確認する。

### 4. 記録に書いてはいけない情報

この手順書の記録欄、Issue、プルリクエストなど公開される場所には、次を**絶対に書かない**。

- **ユーザー名**（例：`C:\Users\なまえ\...` の `なまえ`）
- **端末名・端末ID**（コンピューター名、デバイスIDなど）
- **絶対パス**（`C:\...` のようなフルパス。ファイル名は `recordings/case16.wav` のように相対パスまたはファイル名だけを書く）
- **BitLockerの回復キー、秘密鍵、証明書ファイル、実通話の音声、録音WAV本体**

## 未定の項目

ドライバーの実装（[#9](https://github.com/harmowood/hw-sound-mix-transfer/issues/9)）や環境準備（[#6](https://github.com/harmowood/hw-sound-mix-transfer/issues/6)）の確定後に埋める。

| 項目 | 現在の状態 | 決める場所 |
| --- | --- | --- |
| 仮想マイクの表示名 | `HW Mix Mic 1` / `HW Mix Mic 2` | [#9](https://github.com/harmowood/hw-sound-mix-transfer/issues/9) |
| ドライバーのファイル名（`.sys` / `.inf` / `.cat`）、サービス名、ハードウェアID、提供元 | `HwSoundMixVirtualMic.sys` / `.inf` / `.cat`、`HwSoundMixVirtualMic`、`ROOT\HwSoundMixVirtualMic` / `ROOT\HwSoundMixVirtualMic2`、`Harmowood`。[導入と削除の手順](../../driver/virtual-mic/INSTALL.md) | [#9](https://github.com/harmowood/hw-sound-mix-transfer/issues/9) |
| テスト証明書の名称と拇印 | 未定 | [#6](https://github.com/harmowood/hw-sound-mix-transfer/issues/6) / [#9](https://github.com/harmowood/hw-sound-mix-transfer/issues/9) |
| 使用する録音アプリ名と版 | 未定（下の条件を満たすものを選ぶ） | [#12](https://github.com/harmowood/hw-sound-mix-transfer/issues/12) |
| 条件23（仕様外の要求・乱数入力）を送る検査コマンド | `hwprobe`（[条件23](#条件23制御デバイスへ仕様外の種類の要求と乱数の入力を送る)） | [#12](https://github.com/harmowood/hw-sound-mix-transfer/issues/12) |

## 共通の準備

### 1. 実施環境の記録欄

テストを始める前に記入する。ユーザー名・端末名・絶対パスは書かない。

| 項目 | 記入欄 |
| --- | --- |
| 実施日 | |
| 環境の種類（仮想マシン / テスト専用PC） | |
| Windowsの版・ビルド番号・CPU（x64） | |
| 対象コミットID（短縮ハッシュ） | |
| ドライバーのビルド種別（Debug / Release） | |
| 録音アプリ名と版 | |
| 導入前の録音デバイス一覧（表示名のみ） | |
| 導入前の既定の録音機器 | |
| 復元方法（スナップショット名やバックアップ方式） | |

### 2. コマンドの実行準備

リポジトリのルートフォルダーでPowerShellを開き、録音ファイルの保存先フォルダーを作る（`recordings/` はコミット対象外）。

```powershell
mkdir recordings -Force
dotnet build
```

この手順書では、`hwtone` と `hwmicsend` を次のように実行する（配布用の単体実行ファイルがある場合はそちらに読み替えてよい）。

- 判定プログラム（`hwtone`）：`dotnet run --no-build --project src/HwSoundMix.TestTone.Cli -- ...`
- 送信プログラム（`hwmicsend`）：`dotnet run --no-build --project src/HwSoundMix.MicSend.Cli -- ...`

### 3. 録音アプリとWindowsの設定

[テスト音の仕様](m0-test-tone.md#限界)のとおり、雑音抑制や圧縮があると正常な音でも不合格になる。録音前に必ず次を設定する。

1. **Windowsの設定**
   - 「設定」→「システム」→「サウンド」→「入力」から、仮想マイク（表示名：未定）を開く。
   - 「オーディオの強化」（雑音抑制、エコーキャンセル、自動音量調整など）がある場合は **オフ** にする。
   - テスト中は、他のアプリ（通話アプリ、OBS、Windowsのマイクテスト画面など）が仮想マイクを使っていない状態にする。
2. **録音アプリの設定**
   - 入力デバイスに仮想マイク（表示名：未定）を選ぶ。
   - 保存形式を **WAV（非圧縮PCM）** にする。MP3・M4Aなどの圧縮形式は使わない。
   - 録音形式を選べる場合は **48,000 Hz、モノラル（1チャンネル）、16ビットPCM** にする（44,100 Hzやステレオでも `hwtone analyze` は判定できるが、変換誤差の防止のため 48,000 Hz・モノラル・16ビットを推奨）。
   - アプリ側の雑音抑制、ノイズゲート、自動音量調整（AGC）、エフェクトをすべて **オフ** にする。
   - 保存先は `recordings/` フォルダーにする。

### 4. `hwtone analyze` で録音を判定する手順

録音したWAVファイル（例：`recordings/case16.wav`）を判定するときは、次のコマンドを実行する。

```powershell
dotnet run --no-build --project src/HwSoundMix.TestTone.Cli -- analyze recordings/case16.wav --min-tail 2.5 --json
$LASTEXITCODE
```

- **合格の目安**：終了コード（`$LASTEXITCODE`）が `0`、かつJSONの `"result"` が `"pass"`、各チャンネルの `"codes"` が空 `[]`。
- **不合格（終了コード `1`）**：`"codes"` に入ったコード（`NO_SIGNAL`、`SEGMENTS`、`NOISE`、`TONE_LEN`、`GAP_LEN`、`TAIL`、`FREQ`、`DISTORT`）と、`levelDbfs`・`quietDb`・`gapMs`・`tailSec`・`segments` の値をそのまま記録する。
- **入力エラー（終了コード `2`）**：WAVの保存形式やファイル名を見直す（`NOT_FOUND`、`BAD_WAV`、`UNSUPPORTED_FORMAT`、`TOO_LONG`）。

### 5. 全サンプルが0かを確認する手順（条件17用）

`hwtone analyze` は −55 dBFS未満をまとめて `NO_SIGNAL` と判定する。また、16ビットで録音すると、Windowsが加える雑音で、無音でも±1の値が入る（[実測](m0-driver-environment.md#github-actionsでの導入と録音)）。「全サンプルが0」は、32ビット浮動小数点で受け取る録音プログラム `hwrec` で確かめる。録音デバイスの名前は31文字までで切れるため、`list` の表示をそのまま指定する。

```powershell
dotnet run --no-build --project tests/driver-install/Recorder -- list
dotnet run --no-build --project tests/driver-install/Recorder -- record "<listに出た名前>" 6 recordings/case17.wav
```

- 出力の最後の行が `"result":"ok"` で `"maxAbs":0` なら、受け取った全サンプルが正確に0。

## 受け入れテスト手順（確認条件16〜26）

[受け渡し仕様](m1-mic-interface.md#検証環境で確認するもの)の確認条件16〜26を順に実施する。各項目の記録欄に、ユーザー名・端末名・絶対パスは書かない。

---

### 条件16：通常録音（1回送信＋終了後3秒以上の録音）

- **目的**：仮想マイク経由でテスト音（440 Hz 1秒 → 無音 1秒 → 880 Hz 1秒）が欠落・ひずみ・停止後の再送なしで録音できることを確認する。
- **準備**：
  - 仮想マイク（表示名：未定）が有効で、録音アプリの入力に設定されていること。
  - 「共通の準備」の録音アプリ設定（雑音抑制オフ、WAV保存）が済んでいること。
  - ほかに仮想マイクを録音しているアプリがないこと。
- **操作**：
  1. PowerShellで送信プログラムを起動する（録音開始を最大60秒待つ）：
     ```powershell
     dotnet run --no-build --project src/HwSoundMix.MicSend.Cli -- --delay 3 --wait 60 --repeat 1 --json
     $LASTEXITCODE
     ```
  2. 60秒以内に録音アプリで録音を開始する。
  3. 3秒間の無音のあとテスト音（3秒間）が送られ、`hwmicsend` が終了するまで待つ。
  4. `hwmicsend` が終了してから、**さらに3秒以上**（目安：4〜5秒）録音を続け、録音を停止する。
  5. 録音を `recordings/case16.wav` として保存する。
  6. 判定コマンドを実行する：
     ```powershell
     dotnet run --no-build --project src/HwSoundMix.TestTone.Cli -- analyze recordings/case16.wav --min-tail 2.5 --json
     $LASTEXITCODE
     ```
- **期待値**：
  - `hwmicsend`：終了コード `0`、`"result": "ok"`、`"error": null`、`"sentFrames": 144000`、`"silenceFrames": 0`、`"overrunFrames": 0`。
  - `hwtone analyze`：終了コード `0`、`"result": "pass"`（不合格コードなし）。
- **実測値・合否**：
  - `hwmicsend` 終了コード / 出力要約：
  - `hwtone analyze` 終了コード / 出力要約（`result`, `codes`, `levelDbfs`, `quietDb`, `gapMs`, `tailSec`, 各`frequencyHz`, `residualDb`）：
  - 合否：`[ ] 合格` / `[ ] 不合格`
  - メモ：

---

### 条件17：送信せずに録音

- **目的**：送信プログラムが接続していないとき、仮想マイクが完全な無音（全サンプルが0）を返すことを確認する。
- **準備**：
  - `hwmicsend` が動いていないこと。
  - 仮想マイクを録音しているアプリがないこと。
- **操作**：
  1. `hwmicsend` を起動せずに、「共通の準備」の「5. 全サンプルが0かを確認する手順」で6秒録音し、`maxAbs` を確認する。
  2. 判定コマンドを実行する：
     ```powershell
     dotnet run --no-build --project src/HwSoundMix.TestTone.Cli -- analyze recordings/case17.wav --json
     $LASTEXITCODE
     ```
- **期待値**：
  - 全サンプルが0（`maxAbs=0`）。
  - `hwtone analyze`：`"codes": ["NO_SIGNAL"]`（終了コード `1`）。
- **実測値・合否**：
  - `maxAbs` の実測値：
  - `hwtone analyze` 出力要約：
  - 合否：`[ ] 合格` / `[ ] 不合格`
  - メモ：

---

### 条件18：送信中にプロセスを強制終了

- **目的**：送信プログラムが異常終了したとき、ドライバーが直ちに待ち行列を空にして無音へ戻り、古い音を繰り返さず、録音も継続できることを確認する。
- **準備**：
  - PowerShellを2つ（画面A：送信用、画面B：強制終了用）開く。
  - 録音アプリの入力に仮想マイク（表示名：未定）が設定されていること。
- **操作**：
  1. 画面Aで、繰り返し回数を増やして `hwmicsend` を起動する（止める時間を確保するため `--repeat 10` にする）：
     ```powershell
     dotnet run --no-build --project src/HwSoundMix.MicSend.Cli -- --delay 1 --wait 60 --repeat 10 --json
     ```
  2. 録音アプリで録音を開始する。
  3. 送信が始まってから2〜3秒後（音が送られている最中）に、画面Bまたはタスクマネージャーで `hwmicsend` のプロセスを**強制終了**する（Ctrl+Cは使わない）。
     - タスクマネージャーの場合：「詳細」タブから `hwmicsend.exe` を選び「タスクの終了」。`dotnet.exe` は起動役なので、終了させても送信が続くことがある。
     - PowerShellの場合：`Stop-Process -Name hwmicsend -Force`。
  4. 強制終了後も、録音アプリが止まらず録音を続けていることを確認し、さらに3秒以上録音してから停止する。
  5. 録音を `recordings/case18.wav` として保存する。
  6. `recordings/case18.wav` を再生（または波形表示）し、強制終了した直後から無音になり、直前の音が繰り返されていないことを確認する。
- **期待値**：
  - 強制終了の直後（録音側バッファー長以内のごく短い残りを除き）に無音になり、古い音が繰り返されない。
  - 録音アプリは停止・エラーにならず録音を継続できる。
- **実測値・合否**：
  - 強制終了の方法（タスクマネージャー / `Stop-Process` 等）：
  - 強制終了後の録音継続（続いた / 止まった）：
  - 試聴・波形確認の結果（無音になったか、古い音の繰り返しがないか）：
  - 合否：`[ ] 合格` / `[ ] 不合格`
  - メモ：

---

### 条件19：強制終了の直後に、録音を新しく始めて再実行

- **目的**：条件18の強制終了でドライバーの接続枠が正しく解放され、OS再起動やドライバー再導入なしで再接続・正常録音できることを確認する。
- **準備**：
  - 条件18の直後であること（OS再起動やデバイス再起動を行わない）。
  - 条件18の録音が停止していること。
- **操作**：
  1. PowerShellで `hwmicsend` を1回実行する：
     ```powershell
     dotnet run --no-build --project src/HwSoundMix.MicSend.Cli -- --delay 3 --wait 60 --repeat 1 --json
     $LASTEXITCODE
     ```
  2. 録音アプリで新しく録音を開始する。
  3. `hwmicsend` の終了後、さらに3秒以上録音してから停止し、`recordings/case19.wav` として保存する。
  4. 判定コマンドを実行する：
     ```powershell
     dotnet run --no-build --project src/HwSoundMix.TestTone.Cli -- analyze recordings/case19.wav --min-tail 2.5 --json
     $LASTEXITCODE
     ```
- **期待値**：
  - `IN_USE` などにならず接続できる。
  - `hwmicsend`：終了コード `0`、`"result": "ok"`、`"sentFrames": 144000`、`"silenceFrames": 0`、`"overrunFrames": 0`。
  - `hwtone analyze`：終了コード `0`、`"result": "pass"`（条件16に合格）。
- **実測値・合否**：
  - `hwmicsend` 終了コード / 出力要約：
  - `hwtone analyze` 終了コード / 出力要約：
  - 合否：`[ ] 合格` / `[ ] 不合格`
  - メモ：

---

### 条件20：2つ目の `hwmicsend` を同時に実行

- **目的**：同時に接続できる送信プログラムが1つだけに制限され、2つ目が `IN_USE` で断られても1つ目の録音に影響しないことを確認する。
- **準備**：
  - PowerShellを2つ（画面A：1つ目用、画面B：2つ目用）開く。
- **操作**：
  1. 画面Aで1つ目の `hwmicsend` を起動する：
     ```powershell
     dotnet run --no-build --project src/HwSoundMix.MicSend.Cli -- --delay 3 --wait 60 --repeat 1 --json
     $LASTEXITCODE
     ```
  2. 録音アプリで録音を開始する。
  3. 画面Aが待機中または送信中のあいだに、画面Bで2つ目の `hwmicsend` を実行する：
     ```powershell
     dotnet run --no-build --project src/HwSoundMix.MicSend.Cli -- --delay 1 --wait 10 --repeat 1 --json
     $LASTEXITCODE
     ```
  4. 画面Bの終了コードとJSON出力を確認する。
  5. 画面Aの1つ目が終わるまで待ち、終了後さらに3秒以上録音してから停止する。
  6. 録音を `recordings/case20.wav` として保存し、判定コマンドを実行する：
     ```powershell
     dotnet run --no-build --project src/HwSoundMix.TestTone.Cli -- analyze recordings/case20.wav --min-tail 2.5 --json
     $LASTEXITCODE
     ```
- **期待値**：
  - 2つ目（画面B）：終了コード `3`、`"result": "error"`、`"error": "IN_USE"`。
  - 1つ目（画面A）：影響を受けず終了コード `0`、`"result": "ok"`。
  - `hwtone analyze`：終了コード `0`、`"result": "pass"`。
- **実測値・合否**：
  - 2つ目（画面B）終了コード / 出力要約：
  - 1つ目（画面A）終了コード / 出力要約：
  - `hwtone analyze` 終了コード / 出力要約：
  - 合否：`[ ] 合格` / `[ ] 不合格`
  - メモ：

---

### 条件21：送信中に録音を停止し、再び録音

- **目的**：送信中に録音が止まると送信側が `INTERRUPTED` で終了し、直後に新しく始めた録音に前の録音の音が混ざらないことを確認する。
- **準備**：
  - ほかに仮想マイクを録音するアプリ（Windowsのサウンド設定のテスト画面を含む）が一切動いていないこと。
- **操作**：
  1. PowerShellで繰り返し回数を増やして `hwmicsend` を起動する：
     ```powershell
     dotnet run --no-build --project src/HwSoundMix.MicSend.Cli -- --delay 1 --wait 60 --repeat 5 --json
     $LASTEXITCODE
     ```
  2. 録音アプリで1回目の録音を開始する。
  3. 送信が始まってから2秒ほどで、1回目の録音を停止する。
  4. `hwmicsend` の終了コードとJSON出力を確認する。
  5. `hwmicsend` を再起動しないまま、録音アプリで2回目の録音を5秒ほど行い、`recordings/case21_2.wav` として保存する。
  6. `recordings/case21_2.wav` に前の音が入っていないことを確認する（`hwtone analyze` で `NO_SIGNAL` になること、および試聴で無音であること。録音を `hwrec` で行った場合は `maxAbs` が0であること）：
     ```powershell
     dotnet run --no-build --project src/HwSoundMix.TestTone.Cli -- analyze recordings/case21_2.wav --json
     $LASTEXITCODE
     ```
- **期待値**：
  - `hwmicsend`：終了コード `1`、`"result": "error"`、`"error": "INTERRUPTED"`。
  - 2回目の録音（`recordings/case21_2.wav`）：前の録音の音が残っていない（無音、`NO_SIGNAL`）。
- **実測値・合否**：
  - `hwmicsend` 終了コード / 出力要約：
  - 2回目の録音の判定結果・試聴結果：
  - 合否：`[ ] 合格` / `[ ] 不合格`
  - メモ：

---

### 条件22：送信中にデバイスを無効化、または削除

- **目的**：送信中に仮想マイクを無効化または削除しても、OSが停止せず、送信側が規定のエラーで終了することを確認する。
- **準備**：
  - 管理者権限のPowerShell、またはデバイスマネージャーを開き、仮想マイク（表示名・インスタンスID：未定）を確認しておく。
- **操作**：
  1. 通常のPowerShellで `hwmicsend` を長めに起動する：
     ```powershell
     dotnet run --no-build --project src/HwSoundMix.MicSend.Cli -- --delay 1 --wait 60 --repeat 10 --json
     $LASTEXITCODE
     ```
  2. 録音アプリで録音を開始する。
  3. 送信が始まってから2〜3秒後に、デバイスマネージャーで仮想マイクを右クリックして「デバイスを無効にする」を選ぶ（または管理者権限のPowerShellで `pnputil /disable-device "<インスタンスID（未定）>"`）。
  4. `hwmicsend` の終了コードとJSON出力を確認する。OSが停止・再起動しないことも確認する。
  5. 録音を停止し、無効化したデバイスを元に戻す（デバイスマネージャーで「デバイスを有効にする」、または `pnputil /enable-device "<インスタンスID（未定）>"`）。
  6. （削除も続けて試す場合）同じ手順1〜2のあと、送信中に `pnputil /remove-device "<インスタンスID（未定）>"` を実行して結果を確認し、その後ドライバーを再導入して次の条件へ進む。
- **期待値**：
  - `hwmicsend`：終了コード `1`、`"result": "error"`、`"error"` が `"DEVICE_LOST"` または `"INTERRUPTED"`。
  - OSが停止しない。
- **実測値・合否**：
  - 実施した操作（無効化 / 削除 / 両方）：
  - `hwmicsend` 終了コード / 出力要約：
  - OSの状態（異常なし / 異常あり）：
  - 合否：`[ ] 合格` / `[ ] 不合格`
  - メモ：

---

### 条件23：制御デバイスへ、仕様外の種類の要求と乱数の入力を送る

- **目的**：制御デバイス `\\.\HwSoundMixMic1` に想定外の要求や壊れた入力を送っても、すべてエラーで弾かれ、OSが停止しないことを確認する。
- **準備**：
  - 仮想マイクが有効で、`hwmicsend` が動いていないこと。
  - 検査コマンドは `hwprobe`（`tests/driver-install/Probe`）。期待する番号は[受け渡し仕様の表](m1-mic-interface.md#ドライバーが検査する項目)から求める。接続枠を持たないハンドルへの命令はハンドルを作れないため対象外とし、「仮想マイクが停止中か取り外し中の作成」と「停止前に開いたハンドルへの命令（再開後を含む）」もデバイスの停止・取り外しを伴うため `hwprobe` からは送らない。
- **操作**：
  1. 録音していない状態で検査コマンドを実行する。続けて、録音アプリで録音しながら `idle` を `capture` に替えて実行する：
     ```powershell
     dotnet run --no-build --project tests/driver-install/Probe -- idle 10
     $LASTEXITCODE
     ```
     どちらも `\\.\HwSoundMixMic1` に対して次を送る：
     - 後ろに名前が続くパス（`\\.\HwSoundMixMic1\extra`）、読み書き両方を要求しないオープン、共有モードが0以外のオープン
     - 作成・クリーンアップ・クローズ・DeviceIoControl以外の要求（通常のReadFile / WriteFileなど）
     - 仕様にないIOCTLコード（`0x8A5DA004`、`0x8A5D6008`、`0x8A5DA00C` 以外）
     - `CONNECT` / `STATUS` / `WRITE` に対する出力バッファー不足（56バイト未満）、入力サイズ不正、乱数バイト列の入力
  2. すべての仕様外要求がエラーで返り、OSが停止しないことを確認する。
  3. 終了後、通常どおり条件16を実施できる状態であることを確認する。
- **期待値**：
  - 仕様に反する要求はすべてエラーで返る。
  - OSが停止しない。
- **実測値・合否**：
  - 使用した検査コマンド・件数：
  - エラー返却の結果（すべてエラー / 予期しない成功あり）：
  - OSの状態（異常なし / 異常あり）：
  - 合否：`[ ] 合格` / `[ ] 不合格`
  - メモ：

---

### 条件24：標準設定のDriver Verifierを有効にして16〜23を実施

- **目的**：Windowsのドライバー検査機能（Driver Verifier）を有効にした厳しい条件で、条件16〜23の操作すべてにメモリ違反やロック違反などがないことを確認する。
- **準備**：
  - 検証環境のスナップショット（またはバックアップ）が最新であることを確認する。
  - 仮想マイクのドライバーファイル名（`.sys`：未定）を確認しておく。
- **操作**：
  1. 管理者権限のPowerShellでDriver Verifierの標準設定を有効にする：
     ```powershell
     verifier /standard /driver <ドライバーのsysファイル名（未定）>
     ```
  2. OSを再起動する。
  3. 再起動後、管理者権限のPowerShellで `verifier /query` を実行し、対象ドライバーが監視対象に入っていることを確認する。
  4. 条件16〜23をすべて順に実施する。
  5. 実施中にブルースクリーンや違反の報告が起きないことを確認する。
  6. 終わったら（または中止するときは）、管理者権限のPowerShellで設定を解除し、OSを再起動する：
     ```powershell
     verifier /reset
     ```
- **期待値**：
  - 条件16〜23のすべてでDriver Verifierの違反報告がなく、OSが停止しない。
  - `verifier /reset` と再起動で通常状態に戻る。
- **実測値・合否**：
  - `verifier /query` の確認（監視対象に入った / 入らない）：
  - 16〜23の結果（全項目異常なし / 異常あり）：
  - 違反の報告（なし / あり）：
  - 解除後の再起動確認（完了 / 未完了）：
  - 合否：`[ ] 合格` / `[ ] 不合格`
  - メモ：

---

### 条件25：OS再起動、スリープからの復帰

- **目的**：OSの再起動やスリープからの復帰後も、仮想マイクが消えたり動かなくなったりせず、通常どおり録音できることを確認する。
- **準備**：
  - 仮想マイクが導入・有効化されていること。
  - 条件24のDriver Verifierは解除済みであること。
- **操作**：
  1. **OS再起動**：検証環境のWindowsを通常どおり再起動する。
  2. 再起動後、サウンド設定と録音アプリに仮想マイク（表示名：未定）が表示されることを確認する。
  3. 条件16と同じ手順で録音し、`recordings/case25_reboot.wav` を `hwtone analyze --min-tail 2.5 --json` で判定する。
  4. **スリープからの復帰**：検証環境のWindowsをスリープさせ、数秒〜数十秒後に復帰させる（※仮想マシンでスリープが使えない場合は実施せず、その理由をメモ欄に書く）。
  5. 復帰後、仮想マイクが表示されることを確認し、条件16と同じ手順で録音し、`recordings/case25_sleep.wav` を `hwtone analyze --min-tail 2.5 --json` で判定する。
- **期待値**：
  - OS再起動後、スリープ復帰後のいずれでも、録音デバイスが戻り、条件16（`hwtone analyze --min-tail 2.5`）に合格する。
- **実測値・合否**：
  - OS再起動後のデバイス表示・`hwtone analyze` 結果：
  - スリープ復帰後のデバイス表示・`hwtone analyze` 結果（または未実施の理由）：
  - 合否：`[ ] 合格` / `[ ] 不合格`
  - メモ：

---

### 条件26：ドライバー削除

- **目的**：ドライバーとテスト設定を削除したあと、検証環境が導入前の状態に戻り、元の録音機器が問題なく使えることを確認する。
- **準備**：
  - すべての録音アプリと `hwmicsend` を終了する。
  - 「共通の準備」で記録した「導入前の録音デバイス一覧」と「導入前の既定の機器」を用意する。
- **操作**：
  1. この手順書冒頭の「3. 元に戻す手順」を1〜8の順に実施する。
  2. 再起動後、画面右下の「Test Mode」表示が消えていることを確認する。
  3. Windowsの「設定」→「システム」→「サウンド」→「入力」で録音デバイスの一覧を確認し、導入前の記録と一致すること（仮想マイクが残っていないこと）を確認する。
  4. 元の機器（導入前からあったマイク等）で短時間録音し、正常に録音できることを確認する（※仮想マシンに物理マイクがない場合は、導入前の機器構成と一致することを確認し、物理マイク未確認の旨をメモ欄に書く）。
- **期待値**：
  - 録音デバイスの一覧が導入前と一致する。
  - 元の機器で正常に録音できる。
  - テスト署名やテスト証明書が残っていない。
- **実測値・合否**：
  - 「Test Mode」表示の消滅（消えた / 残っている）：
  - 録音デバイス一覧の導入前との一致（一致 / 不一致）：
  - 元の機器での録音確認（できた / できない / 物理マイクなしのため未確認）：
  - 合否：`[ ] 合格` / `[ ] 不合格`
  - メモ：

## 総合結果と切り分けの記録

すべての項目を終えたら（または途中で中止したら）記入する。ユーザー名・端末名・絶対パスは書かない。

| 条件 | 内容 | 合否 |
| ---: | --- | --- |
| 16 | 通常録音（`hwtone analyze --min-tail 2.5`） | |
| 17 | 送信せずに録音（全サンプルが0） | |
| 18 | 送信中の強制終了 | |
| 19 | 強制終了直後の再接続・通常録音 | |
| 20 | 2つ目の `hwmicsend` 同時実行（`IN_USE`） | |
| 21 | 送信中の録音停止・再録音（`INTERRUPTED`） | |
| 22 | 送信中のデバイス無効化・削除 | |
| 23 | 仕様外の要求と乱数入力 | |
| 24 | Driver Verifier有効での16〜23 | |
| 25 | OS再起動・スリープ復帰 | |
| 26 | ドライバー削除と元の機器への復元 | |

- **不合格だった場合の切り分けメモ**（送信プログラム・ドライバー・録音先のどこで途切れたか）：
- **未確認の項目と理由**（例：仮想マシンでスリープが使えなかった、物理マイクがなかった等）：
- **次の一手**：
