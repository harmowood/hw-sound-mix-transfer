# M0 ドライバー開発環境

[開発計画](../development-plan.md) · [AIの役割分担](../ai-roles.md) · 確認日 2026-12-27

**状態**　公式資料で条件を確認した段階。実際のインストール、ビルド、ドライバーの導入は未実施。Museの調査結果をClaude Codeが原文と照合してまとめた。

## 採用候補

| 項目 | 候補 | 根拠 |
| --- | --- | --- |
| Visual Studio | 2026 Community（Stable） | WDKの既定の組み合わせ [1][2] |
| WDK | 10.0.28000.3231 | 同上 |
| Windows SDK | 10.0.28000系 | WDKとビルド番号をそろえる [1] |
| 予備 | Visual Studio 2022とWDK 26100.6584 | 2026で問題が出た場合の公式の代替 [1][2] |

- SDKとWDKはビルド番号の一致が必須。末尾のQFE値は通常一致しなくてよいが、新しいQFEのヘッダーにしかない機能を使う場合は一致が必要 [1]。
- Visual Studio 18.11.4 **LTSC** は避ける。同梱のMSVC 14.52で、`immintrin.h` か `ammintrin.h` に依存するドライバーのビルドが警告C4392で失敗することがある。公式の回避策は18.11.4 Stableか、それ以前の対応版 [1]。
- Visual Studio 18.5以降では、Driver Test Explorerにテストが表示されない不具合がある [3]。このプロジェクトの合否判定には使わない。

## ビルド用PCの準備

ビルドだけなら、テスト署名の有効化などの保護設定の変更は要らない。公式のWinGet構成を使うと、必要な部品をまとめて入れられる [4]。

```powershell
winget configure -f "https://raw.githubusercontent.com/microsoft/Windows-driver-samples/main/_wdk_utils/winget/configs/wdk-vscommunity.dsc.yaml"
```

Visual Studio 2026用のこの構成には、C++のデスクトップ開発とWindows Driver Kitに加え、次の部品が含まれる [5]。

- x64/x86、ARM64、ARM64EC用のビルドツールとSpectre対策ライブラリ
- Spectre対策版のATLとMFC

構成ファイルは更新されることがある。実行前に内容を読み、実際に入った版を記録する。SysVADのサンプルページはVisual Studio 2019用の部品を挙げているが [6]、現在のソースは上の構成と同じリポジトリにある。この構成を入れたPCでのビルドは未確認。

## GitHub Actionsでのビルド

C#のテストとドライバーのビルドには、GitHubのWindows環境を使う。自分のPCにVisual StudioやWDKを入れなくてもビルドできる。導入と録音の試験も[一部はできる](#github-actionsでの導入と録音)。

2026-12-27に、仮想マイクの土台にするsimpleaudiosample [11] と、参考用のSysVAD [10] のDebug・x64が、どちらも警告とエラーなしでビルドできた。いずれもコミット bc62075 の未変更のソースを使った。

| 項目 | 使った版 |
| --- | --- |
| 実行環境 | `windows-2025-vs2026`、イメージ 20261213.340.1 |
| Visual Studio | Enterprise 2026 18.13.0 |
| WDK、Windows SDK | 10.0.28000.3231（NuGetパッケージ） |

- ビルドにはサンプル付属の `Build-Samples.ps1` を使う。MSBuildを直接呼ぶと、`stampinf.exe` が見つからず失敗した。サブモジュールの `wil` も必要。
- 再確認するときは、GitHubのActions画面で `Driver sample build check` を開き、サンプルを選んで手動で実行する。

## GitHub Actionsでの導入と録音

2026-12-27に、GitHubが用意する使い捨てのWindowsで、テスト署名したドライバーの導入、録音、削除ができた [12][13][14]。環境は上のビルドと同じイメージで、Windows Server 2025（ビルド26100）。GitHubの公式イメージは最初からTESTSIGNINGが有効で [15]、実測でもSecure Bootは無効だった。普段使うPCには何も入れない。

| 試したこと | simpleaudiosample（未変更） | 仮想マイク（`be80c8a`、作成中） |
| --- | --- | --- |
| 導入、読み込み、録音デバイスの表示 | できた | できた |
| 録音 | 1000 Hzの正弦波、−9 dBFS | 送信なしで全サンプル0 |
| 録音していないときの無効化、有効化、削除 | できた。音声デバイスの一覧も導入前に戻った | 同左 |
| 録音中の無効化、削除 | OSは停止しないが、再起動待ちになる | 同左 |
| 再起動なしのDriver Verifier | 導入後に有効にする方法は未実施 | 有効にでき、録音中も違反なし |
| テスト音の送信（条件16、18〜21） | 対象外 | 未実施。制御デバイスが未実装 |

- **実行方法**　Actions画面で `Driver install check` を開き、対象と、仮想マイクのソースを読むブランチを選んで手動で実行する。結果の表は実行結果の画面に出る。録音したWAVは7日間残る。
- **条件16〜21**　送信プログラムがつながるようになると、同じワークフローが自動で試す。スクリプトのこの部分は、まだ成功した実績がない。
- **再起動が要る試験はできない**　条件25、TESTSIGNINGを戻す確認、標準設定すべてのDriver Verifier（条件24）が当たる。再起動なしで使えるのは標準の検査のうち7種類で、デッドロック、DMA、WDFの検査は使えない [16]。ドライバーを読み込んだ後に有効にするため、読み込み時の処理も検査できない。
- **録音中の無効化と削除**　`pnputil` が終了コード3010（再起動待ち）を返し、デバイスは録音の終了まで動き続けた。未変更のサンプルでも同じ。条件22で `DEVICE_LOST` になるかは、この環境では確かめられない可能性がある。
- **16ビットの録音は±1になる**　仮想マイクを16ビットで録音すると、無音でも最大値が1になった。32ビット浮動小数点では、すべて0だった。Windowsが変換時に加える雑音（ディザー）とみられる。条件17で「全サンプルが0」を確かめるときは、浮動小数点で録音する。
- **この環境で言えないこと**　実機での音切れと遅延、Windows 11での動作、メモリ整合性が有効なときの動作、物理マイクとの共存、録音アプリの画面操作。

## テスト環境の条件

ドライバーの導入は、普段使うPCでは行わない。SysVADの公式手順も、導入と実行には2台目のコンピューターを使うとしている [6]。再起動を伴う検証には仮想マシンを使う。作り方は[VMware検証環境の導入手順](m0-vm-setup.md)に従う。

1. **テスト署名を有効にする**　管理者のコマンドプロンプトで `bcdedit -set TESTSIGNING ON` を実行し、再起動する。Secure Bootが有効だと拒否されることがあり、その場合はBIOSで無効にする。BitLockerも影響する場合がある [7]。
2. **ドライバーに署名する**　メモリ整合性（HVCI）が有効な場合も、自作のテスト証明書で署名すればよい。未署名は不可 [7]。
3. **証明書を入れる**　ドライバーファイルとカタログの署名に使ったテスト証明書を、「信頼されたルート証明機関」と「信頼された発行元」の**両方**に追加する [8]。対象はローカルコンピューターのストア。

## 元に戻す順序

下の順序はこのプロジェクトの手順案で、公式にまとまった手順はない。M1で実際に試して確定する。

1. デバイスを削除する。`pnputil /remove-device "<インスタンスID>"`（Windows 10 2004以降）[9]
2. `pnputil /enum-drivers` で対象の `oem番号.inf` を調べ、`pnputil /delete-driver oem番号.inf /uninstall` で削除する [9]。ほかのドライバーを消さないよう、提供元と元のファイル名を確認する。`/force` は通常使わない。
3. 追加したテスト証明書を、両方のストアから拇印で特定して削除する。
4. `bcdedit -set TESTSIGNING OFF` を実行し、再起動する [7]。
5. Secure BootとBitLockerを変更前の状態に戻す。
6. 「Test Mode」の表示が消え、録音デバイスの一覧が変更前と一致し、元の機器で録音できることを確認する。

## 導入前に残す記録

公開リポジトリには、ユーザー名、端末ID、回復キーを書かない。

- [ ] Windowsの版とビルド番号、CPUの種類
- [ ] Secure Boot、BitLocker、メモリ整合性、TESTSIGNINGの現在の状態
- [ ] BitLockerを使っている場合、回復キーを本人が取り出せること
- [ ] 録音デバイスの一覧と既定の機器
- [ ] 復元方法（仮想マシンのスナップショット、またはディスク全体のバックアップ）と、復元を試した結果

## 未確認事項

- 実際に入るWindows SDKのQFE値。
- 自分のPCに入れたVisual Studio 2026 CommunityとWDKで、simpleaudiosampleをビルドできるか。
- 仮想マシンで録音デバイスの試験が十分にできるか。できても実機での確認は別に行う。

## 出典

1. [Download the WDK](https://learn.microsoft.com/en-us/windows-hardware/drivers/download-the-wdk)（2026-11-23更新）
2. [Other WDK downloads](https://learn.microsoft.com/en-us/windows-hardware/drivers/other-wdk-downloads)（2026-11-17更新）
3. [WDK known issues](https://learn.microsoft.com/en-us/windows-hardware/drivers/wdk-known-issues)（2026-05-30更新）
4. [Install the WDK using WinGet](https://learn.microsoft.com/en-us/windows-hardware/drivers/install-the-wdk-using-winget)（2026-11-17更新）
5. [wdk-vscommunity.dsc.yaml](https://github.com/microsoft/Windows-driver-samples/blob/bc620750290b6bd463a8168ade5e54255ab9cac7/_wdk_utils/winget/configs/wdk-vscommunity.dsc.yaml)（コミット bc62075）
6. [SysVAD sample](https://learn.microsoft.com/en-us/samples/microsoft/windows-driver-samples/sysvad-virtual-audio-device-driver-sample/)（2025-01-15付）
7. [TESTSIGNING boot configuration option](https://learn.microsoft.com/en-us/windows-hardware/drivers/install/the-testsigning-boot-configuration-option)（2025-04-23更新）
8. [Installing a test certificate on a test computer](https://learn.microsoft.com/en-us/windows-hardware/drivers/install/installing-a-test-certificate-on-a-test-computer)（2025-03-25更新）
9. [PnPUtil command syntax](https://learn.microsoft.com/en-us/windows-hardware/drivers/devtest/pnputil-command-syntax)（2025-11-12更新）
10. [SysVADの試行ビルド](https://github.com/harmowood/hw-sound-mix-transfer/actions/runs/52076570837)（2026-12-27実行。ログは一定期間後に消える）
11. [simpleaudiosampleのビルド](https://github.com/harmowood/hw-sound-mix-transfer/actions/runs/52082740381)（同上）
12. [simpleaudiosampleの導入と録音](https://github.com/harmowood/hw-sound-mix-transfer/actions/runs/52102640992)（2026-12-27実行。ログは一定期間後に消える）
13. [仮想マイクの導入と録音](https://github.com/harmowood/hw-sound-mix-transfer/actions/runs/52103200824)（同上）
14. [16ビットで録音した実行](https://github.com/harmowood/hw-sound-mix-transfer/actions/runs/52101323036)（同上）
15. [windows-2025-vs2026のイメージ定義](https://github.com/actions/runner-images/blob/main/images/windows/templates/build.windows-2025-vs2026.pkr.hcl)
16. [Driver Verifier Command Syntax](https://learn.microsoft.com/en-us/windows-hardware/drivers/devtest/verifier-command-line)
