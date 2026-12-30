# 仮想マイクを検証環境に導入し、元に戻す

**2本版の手順は未実施。** 1本版の自動試験では、GitHub Actions の使い捨て環境で[導入、録音、削除ができた](../../docs/specs/m0-driver-environment.md#github-actionsでの導入と録音)が、再起動と復元は確かめていない。本人が対象と復元方法を確認し、導入・削除・再起動を了承した、復元できる検証環境だけで使う。普段使う PC では実行しない。ビルドや部品テストにこの手順は不要。

## 事前の確認

1. Windows 11 x64 の仮想マシンかテスト専用 PC を用意する。[導入前の記録](../../docs/specs/m0-driver-environment.md#導入前に残す記録)を埋め、スナップショットかディスク全体のバックアップから復元できることを試す。録音機器の一覧と既定の機器も控える。
2. [受け入れテスト](../../docs/specs/m1-acceptance-test.md)の中止条件と記録の制限を確認する。OS の停止、不安定な動作、Verifier 違反があれば中止し、下の復元手順に進む。記録に実通話は使わない。端末 ID、絶対パス、証明書、音声、ダンプは公開しない。
3. 同じコミット・構成のテスト署名済みパッケージ（`HwSoundMixVirtualMic.inf`、`.sys`、`.cat`）と、署名に使ったテスト証明書の公開部分（`.cer`）を用意する。SYS と CAT の署名者の拇印をビルド側の記録と照合する。署名者が異なる場合は両方を確認する。秘密鍵は持ち込まない。[ビルド用 CI](../../.github/workflows/driver.yml) はパッケージを公開しない。

## 1本版から切り替える場合

古い端点名が残ることがあるため、上書き更新はしない。送信・録音アプリを閉じ、スナップショットを作る。下の導入手順4の一覧で旧版のインスタンス ID、公開名、録音機器を控える。[削除と復元](#削除と復元)の手順1〜3で旧版の1台とパッケージを削除する。3010なら了承済みの再起動後に消えたことを確認してから進む。新旧の署名者を照合し、不要になったテスト証明書は今回追加したものだけを削除する。

## 導入

以下は検証環境の管理者 PowerShell で行う。コマンドは一つずつ結果を確認する。

1. [テスト署名](https://learn.microsoft.com/en-us/windows-hardware/drivers/install/the-testsigning-boot-configuration-option)が無効なら、了承した範囲で `bcdedit -set TESTSIGNING ON` を実行して再起動する。Secure Boot などにより拒否されたときは中止し、保護設定をその場で変えない。
2. ローカルコンピューターの証明書管理（`certlm.msc`）で、確認した自己署名の[テスト証明書](https://learn.microsoft.com/en-us/windows-hardware/drivers/install/installing-a-test-certificate-on-a-test-computer)を「信頼されたルート証明機関」と「信頼された発行元」にインポートする。ストアごとに今回追加した拇印を手元に控える。
3. `pnputil /enum-devices /deviceids` で同じハードウェア ID の既存デバイスがないことを確認する。パッケージのフォルダーで WDK の x64 版 [DevCon](https://learn.microsoft.com/en-us/windows-hardware/drivers/devtest/devcon-install) を使い、2本版（1.1.0.0）では次を1回ずつ実行する。1本だけ使う場合は1行目だけでよい。繰り返すと別のデバイスが作られる。

   ```powershell
   devcon.exe install .\HwSoundMixVirtualMic.inf 'ROOT\HwSoundMixVirtualMic'
   devcon.exe install .\HwSoundMixVirtualMic.inf 'ROOT\HwSoundMixVirtualMic2'
   ```

4. `pnputil /enum-devices /class Media /deviceids /drivers` と `pnputil /enum-drivers` で、作成されたデバイスの**インスタンス ID** と公開名（`oem番号.inf`）を控える。インスタンス ID の連番からはマイク番号を判断できない。上記のハードウェア ID の完全一致、元の INF 名、提供元 `Harmowood` を照合する。導入したデバイスがそれぞれ正常で、Windows の入力一覧に `HW Mix Mic 1` と、2本目も入れた場合は `HW Mix Mic 2` が1件ずつ増えたことを確認する。失敗時は残ったデバイスやパッケージを確認して復元する。古いハンドルが残る場合は、送信・録音アプリをすべて閉じる。
5. 既定の機器を変更せず、通話アプリなどで仮想マイクを選び直す。合成テスト音と無音で受け入れ条件16〜25を確認する。無効化などが再起動待ち（3010）なら、その時点で取り外し成功と判定しない。

## 2本目だけ削除する場合

送信・録音を終了し、下の手順2で2本目（`ROOT\HwSoundMixVirtualMic2`）のインスタンス ID だけを指定する。1本目が正常で、2本目だけが消えたことを確認する。パッケージと証明書は共有しているため残す。`/delete-driver /uninstall` は1本目も停止させる。

## 削除と復元

緊急時は導入前のスナップショットかバックアップに戻す。条件26で手動削除を検証する場合は、次の順で進める。

1. 録音アプリと `hwmicsend` を終了する。試験で Driver Verifier を有効にした場合は `verifier /reset` を実行する。
2. [PnPUtil](https://learn.microsoft.com/en-us/windows-hardware/drivers/devtest/pnputil-command-syntax) で上記の一覧を再確認する。全削除では下の値を控えた実値に置き換え、導入したデバイスごとに1回ずつ実行する。対象を一意に特定できない場合は削除せず、スナップショットなどから復元する。

   ```powershell
   pnputil /remove-device "<導入時のインスタンス ID>"
   ```

3. 両方のデバイスが消えたことを確認してから、共通パッケージを1回だけ削除する。再起動待ちなら了承済みの検証環境を再起動して確認する。次に、元のファイル名が `HwSoundMixVirtualMic.inf`、提供元が `Harmowood` で今回追加した公開名だけを指定する。`/force` は使わない。

   ```powershell
   pnputil /delete-driver oem番号.inf
   ```

4. `certlm.msc` で両ストアから今回追加した証明書だけを拇印で特定して削除する。今回有効にしたテスト署名は `bcdedit -set TESTSIGNING OFF` で解除する。テスト署名の解除か手順1の Driver Verifier の解除を行った場合は、反映のため再起動する。変更していた保護設定は導入前に戻す。
5. デバイスとパッケージが消え、テスト署名、証明書、録音機器の一覧と既定の機器が導入前と一致することを確かめる。元の機器で短いテスト録音を行う。機器がない環境では未確認と記録する。復元だけを行った場合は手動削除の合格に含めない。

## 旧版に戻す場合

全削除と復元を終えてから、事前に保管した旧版の署名と証明書を再確認し、旧版のフォルダーで導入手順3の1行目だけを1回実行する。以前の名前で1本だけ現れることを確かめ、通話アプリなどで選び直す。問題があれば切り替え前のスナップショットへ戻す。
