# M0 VMware検証環境の導入手順

[開発計画](../development-plan.md) · [M0 ドライバー開発環境](m0-driver-environment.md) · 確認日 2026-12-27

**状態**　公式資料をもとに作った手順案。実際の導入は未実施で、画面の表示は異なる場合がある。試した結果で直す。

VMware Workstation Pro 26H2の仮想マシンに検証用のWindows 11を入れ、いつでも戻せる状態を作る。テスト用ドライバーは、この仮想マシンの中だけに入れる。

- **ホスト**　普段使うPC。Secure Boot、メモリ整合性、テスト署名の設定は変えない。
- **ゲスト**　仮想マシンの中のWindows。テスト署名とドライバーの導入はこちらだけで行う。

「管理者のPowerShell」は、スタートボタンを右クリックし、「ターミナル (管理者)」を選んで開く。

## 始める前に決めること

- [ ] ホストで「Windows ハイパーバイザー プラットフォーム」を有効にし、再起動してよいか
- [ ] Broadcomのアカウントを作り、VMware Workstation Proを入れてよいか
- [ ] ゲスト用のWindowsに何を使うか

ゲスト用のWindowsは次のどちらかを選ぶ。ホストのライセンスは使い回せない。ライセンス条項では、1つのライセンスで使えるのは物理か仮想の1台だけ [1]。

| 候補 | 条件 |
| --- | --- |
| Windows 11 Enterprise 評価版（26H2、日本語あり） | 90日間。登録、ライセンス認証、Microsoftアカウントでのサインインが必要。期限後は1時間ごとにシャットダウンする。Microsoftは、IT担当者以外にはインストールを勧めていない [2] |
| 別に用意したWindows 11のライセンス | 期限なし。仮想マシン1台につき1つ必要 [1] |

## 1. ホストを準備する

1. 開いているファイルを保存し、大切なデータをバックアップする。
2. 仮想マシンの置き場所を決める。空き容量は100 GB以上を目安にする。リポジトリの中には置かない。
3. 管理者のPowerShellで現在の状態を確認し、表示された `State` を控える。元に戻すときに使う。

   ```powershell
   Get-WindowsOptionalFeature -Online -FeatureName HypervisorPlatform
   ```

4. `State` が `Disabled` なら有効にする。終わったら、自分でホストを再起動する。画面で行う場合は、「Windows の機能の有効化または無効化」で「Windows ハイパーバイザー プラットフォーム」を選ぶ。

   ```powershell
   Enable-WindowsOptionalFeature -Online -FeatureName HypervisorPlatform -NoRestart
   ```

Hyper-Vが有効なホストでこの機能がないか古いと、Workstation Proは起動しない [3]。Hyper-Vの上で動くVBSが有効なPCも、この機能を使う方式で仮想マシンを動かす [4]。この方式では、仮想マシンの中でさらに仮想マシンを動かすことはできず、処理が遅くなる場合がある [5]。

## 2. VMware Workstation Proを入れる

1. Broadcomの[サポートポータル](https://support.broadcom.com/)に本人がサインインし、VMware Workstation Pro 26H2のWindows版を取得する。個人利用も商用利用も無料で、ライセンスキーは要らない [6]。ほかの配布サイトからは取得しない。
2. ファイルのプロパティでデジタル署名を開き、署名者がBroadcomかVMwareで、署名が有効なことを確認する。
3. 管理者の権限でインストーラーを実行し、画面の案内に従う。求められたらホストを再起動する [7]。
4. 起動できることを確認し、「Help」の「About」に表示された版を記録する。

## 3. 仮想マシンを作る

1. 選んだWindows 11のISOを、Microsoftの公式ページから取得する。
2. 「File」→「New Virtual Machine」→「Custom」を選ぶ [8]。
3. 「Install the guest operating system later」を選び、ゲストOSは「Windows 11 x64」にする。ISOを先に指定すると、自動インストールになって途中で止まることがあるため。
4. 暗号化の範囲は、仮想TPMに必要な最小限のファイルだけを選ぶ。パスワードを決め、パスワード管理ソフトなどに保存する。忘れると仮想マシンを使えなくなる [9]。Windows 11では仮想TPMが自動で追加される。作成後も、暗号化と仮想TPMは外さない [8]。
5. ファームウェアは「UEFI」にする [8]。後のテスト署名で無効にする必要があるため、Secure Bootは選ばない。
6. 構成は次を目安にする。

   | 項目 | 目安 |
   | --- | --- |
   | プロセッサ | 合計2〜4コア。ホストの物理コア数の半分以下 |
   | メモリ | 4〜8 GB。ホストの搭載量の半分以下 |
   | ディスク | 80 GB |
   | ネットワーク | NAT |

7. ウィザードを完了して仮想マシンを作る。次に「VM」→「Settings」→「Hardware」のCD/DVDドライブに、ISOを指定する。「Connect at power on」が選ばれていることを確認する。
8. 仮想マシンを起動する。「Press any key to boot from CD or DVD」と出たら、画面の中をクリックしてすぐにキーを押す。
9. Windowsをインストールし、更新を済ませる。
10. 「VM」メニューの「Install VMware Tools」で、VMware Toolsを入れる [10]。

Secure Bootの設定は、仮想マシンの電源を切ってから「VM」→「Settings」→「Options」→「Advanced」で確認する [11]。

## 4. ゲストの状態を記録する

ゲストの中で、管理者のPowerShellから実行する。

```powershell
Get-ComputerInfo -Property OsName, OsVersion, OsBuildNumber, OsArchitecture
Confirm-SecureBootUEFI
bcdedit /enum '{current}'
manage-bde -status
Get-CimInstance -Namespace root\Microsoft\Windows\DeviceGuard -ClassName Win32_DeviceGuard |
  Select-Object VirtualizationBasedSecurityStatus, SecurityServicesRunning
Get-PnpDevice -Class AudioEndpoint -PresentOnly | Select-Object Status, FriendlyName
```

- `Confirm-SecureBootUEFI` は `False` になるはず。
- `testsigning` の行がないか `No` なら、テスト署名は無効。
- `VirtualizationBasedSecurityStatus` が `2` ならVBSが動作中。`SecurityServicesRunning` に `2` があれば、メモリ整合性が動作中 [18]。
- BitLockerが有効なら、回復キーを本人が取り出せることを確認する。
- 既定の録音デバイスは、「設定」→「システム」→「サウンド」で確認する。

記録する項目は[導入前に残す記録](m0-driver-environment.md#導入前に残す記録)に従う。ユーザー名、端末ID、回復キー、暗号化のパスワードは公開しない。

## 5. スナップショットを取り、復元を試す

スナップショットは、ゲストを**シャットダウンしてから**取る。電源を入れたままや一時停止中のものは、CPU機能の条件が変わると復元に失敗することがある [12]。

1. ゲストをシャットダウンする。
2. 「VM」→「Snapshot」→「Take Snapshot」で、`01-clean` という名前のスナップショットを取る [13]。
3. ゲストを起動し、デスクトップに `restore-test.txt` を作ってシャットダウンする。
4. 「VM」→「Snapshot」→「Snapshot Manager」で `01-clean` を選び、「Go To」で戻す [14]。
5. ゲストを起動し、`restore-test.txt` がなく、録音デバイスの一覧が手順4の記録と同じことを確認する。

ここまでできたら、Issue 6の完了条件「復元を一度試す」を満たす。スナップショットは同じディスクにあるため、バックアップの代わりにはならない。

## 6. テスト署名を有効にする

**ゲストの中だけで行う。** 実行前に、VMwareの画面の中のPowerShellであることを確かめる。手順4でBitLockerが有効だった場合は、回復キーを手元に用意する。再起動のときに求められることがある。

1. 管理者のPowerShellで実行し、ゲストを再起動する。

   ```powershell
   bcdedit /set testsigning on
   ```

2. デスクトップの右下に「テスト モード」と表示されることを確認する。
3. シャットダウンし、`02-testsigning` という名前のスナップショットを取る。

証明書とドライバーの導入は、M1で個別に了承を得てから行う。まず公式サンプルをそのまま入れ、仮想マシンで動くことを確かめる。

## ファイルの受け渡しと音

- ビルドしたドライバーは、読み取り専用の共有フォルダーで渡す。「VM」→「Settings」→「Options」→「Shared Folders」で「Always enabled」を選び、受け渡し専用のフォルダーを追加し、「Read-only」を選ぶ [15]。ゲストでは、エクスプローラーのアドレス欄に `\\vmware-host\Shared Folders\` を入れて開く [19]。リポジトリやユーザーフォルダーの全体は共有しない。
- 録音したWAVを取り出すときは、ドラッグアンドドロップを使う。ホストへ移すのは、録音したWAVと記録だけにする。
- 仮想のサウンドカードは、ホストの録音機器につながることがある。使わないときは「VM」→「Settings」→「Hardware」→「Sound Card」で「Connected」を外す [16]。試験には合成したテスト音だけを使う。
- 仮想マシンでは、導入、削除、異常終了、再起動、音の順序を確かめる。音切れと遅延の合否は、実機で測って決める。

## うまくいかないとき

| 症状 | 対応 |
| --- | --- |
| VMwareや仮想マシンが起動しない | 手順1の機能が有効で、再起動済みかを確認する。ホストのVBSやメモリ整合性は無効にしない |
| WindowsのインストールでPCの要件を満たさないと出る | ゲストの電源を切り、Secure Bootを有効にしてインストールする。手順6の前に無効へ戻す |
| `bcdedit` がSecure Bootのため拒否される | ゲストの電源を切り、仮想マシンの設定でSecure Bootを外す |
| ゲストが固まる、起動しない | 電源を切り、`02-testsigning` か `01-clean` に戻す |
| スナップショットに戻せない | 仮想マシンを作り直す。ホストには影響しない |

解決しなければ、エラーの全文と試した内容を記録して止める。ホストの保護設定を下げて回避しない。

## ホストを元に戻す

1. 必要なWAVと記録を取り出し、ゲストの電源を切る。「VM」→「Manage」→「Delete from Disk」で仮想マシンを削除する [20]。一覧から外すだけでは、ファイルがディスクに残る。
2. インストーラーをもう一度実行し、「Remove」を選んでVMware Workstation Proを削除する [17]。手元になければ、Windowsの「設定」→「アプリ」→「インストールされているアプリ」から削除する。
3. 手順1で控えた `State` が `Disabled` だった場合だけ、次を管理者のPowerShellで実行し、ホストを再起動する。その後に入れたほかのソフトが使っている場合は変えない。

   ```powershell
   Disable-WindowsOptionalFeature -Online -FeatureName HypervisorPlatform -NoRestart
   ```

## 未確認事項

- Windows 11 HomeとVBSが有効なホストで、この手順どおりに動くか。公式資料にはエディションの記載がない。
- Broadcomのサポートポータルでの画面の流れと、アカウント登録で求められる項目。
- VMwareの仮想マシンでSysVADやsimpleaudiosampleが動くか。実例は見つかっていない。
- 暗号化した仮想マシンでのスナップショットの制約。
- Secure Bootを選ばない構成で、Windows 11 26H2をインストールできるか。

## 出典

VMwareの資料は、特に書かない限り2026-12-16更新。

1. [Windows 11のライセンス条項（OEM版、英語）](https://www.microsoft.com/content/dam/microsoft/usetm/documents/windows/11/oem-%28pre-installed%29/UseTerms_OEM_Windows_11_English.pdf) 2.b、2.d(iv)
2. [Windows 11 Enterprise 評価版](https://www.microsoft.com/ja-jp/evalcenter/evaluate-windows-11-enterprise)（更新日の記載なし）
3. [Host VBS Mode Compatibility with Windows Version][vbs-compat]
4. [Host VBS Mode on Workstation][vbs-mode]
5. [Limitations of Host VBS Mode][vbs-limits]
6. [VMware Workstation Pro 26H2 Release Notes](https://techdocs.broadcom.com/us/en/vmware-cis/desktop-hypervisors/workstation-pro/26H2/release-notes/vmware-workstation-pro-26h2-release-notes.html)、[無料化の発表](https://blogs.vmware.com/cloud-foundation/2024/11/11/vmware-fusion-and-workstation-are-now-free-for-all-users/)（2024-11-11）
7. [Install Workstation Pro on a Windows Host][install]
8. [Install Windows 11 on a Virtual Machine][win11]
9. [Configuring Encryption for a Virtual Machine][encryption]
10. [Installing VMware Tools][tools]
11. [Configuring the Firmware Type for a Virtual Machine][firmware]
12. [Limitations in the VMs Suspend/Resume Operation][suspend]
13. [Take a Snapshot of a Virtual Machine][snap-take]
14. [Revert to a Snapshot][snap-revert]
15. [Enable a Shared Folder for a Virtual Machine][shared]
16. [Configuring Sound Card Settings][sound]
17. [Uninstall Workstation Pro from a Windows Host][uninstall]
18. [Enable memory integrity](https://learn.microsoft.com/en-us/windows/security/hardware-security/enable-virtualization-based-protection-of-code-integrity)
19. [View Shared Folders in a Windows Guest][shared-view]
20. [Delete a Virtual Machine][delete]

[vbs-compat]: https://techdocs.broadcom.com/us/en/vmware-cis/desktop-hypervisors/workstation-pro/26H2/using-vmware-workstation-pro/running-workstation-on-a-hyper-v-enabled-host/host-vbs-mode-compatibility-with-windows-version.html
[vbs-mode]: https://techdocs.broadcom.com/us/en/vmware-cis/desktop-hypervisors/workstation-pro/26H2/using-vmware-workstation-pro/running-workstation-on-a-hyper-v-enabled-host/host-vbs-mode-on-workstation.html
[vbs-limits]: https://techdocs.broadcom.com/us/en/vmware-cis/desktop-hypervisors/workstation-pro/26H2/using-vmware-workstation-pro/running-workstation-on-a-hyper-v-enabled-host/limitations-of-host-vbs-mode.html
[install]: https://techdocs.broadcom.com/us/en/vmware-cis/desktop-hypervisors/workstation-pro/26H2/using-vmware-workstation-pro/installing-and-using-workstation-pro/installing-workstation-pro/install-workstation-pro-on-a-windows-host.html
[win11]: https://techdocs.broadcom.com/us/en/vmware-cis/desktop-hypervisors/workstation-pro/26H2/using-vmware-workstation-pro/creating-virtual-machines-in-workstation-user-guide/create-a-new-virtual-machine-on-the-local-host/install-windows-11-on-a-virtual-machine-in-workstation.html
[encryption]: https://techdocs.broadcom.com/us/en/vmware-cis/desktop-hypervisors/workstation-pro/26H2/using-vmware-workstation-pro/configuring-virtual-machine-option-settings/configuring-access-control-for-a-virtual-machine.html
[tools]: https://techdocs.broadcom.com/us/en/vmware-cis/desktop-hypervisors/workstation-pro/26H2/using-vmware-workstation-pro/creating-virtual-machines-in-workstation-user-guide/installing-and-upgrading-vmware-tools/installing-vmware-tools.html
[firmware]: https://techdocs.broadcom.com/us/en/vmware-cis/desktop-hypervisors/workstation-pro/26H2/using-vmware-workstation-pro/configuring-virtual-machine-option-settings/configuring-advanced-options-for-a-virtual-machine/configuring-the-firmware-type-for-a-virtual-machine.html
[suspend]: https://techdocs.broadcom.com/us/en/vmware-cis/desktop-hypervisors/workstation-pro/26H2/using-vmware-workstation-pro/running-workstation-on-a-hyper-v-enabled-host/limitations-in-the-vms-suspend-resume-behaviour.html
[snap-take]: https://techdocs.broadcom.com/us/en/vmware-cis/desktop-hypervisors/workstation-pro/26H2/using-vmware-workstation-pro/using-virtual-machines-in-workstation-pro-user-guide/taking-snapshots-of-virtual-machines/take-a-snapshot-of-a-virtual-machine.html
[snap-revert]: https://techdocs.broadcom.com/us/en/vmware-cis/desktop-hypervisors/workstation-pro/26H2/using-vmware-workstation-pro/using-virtual-machines-in-workstation-pro-user-guide/taking-snapshots-of-virtual-machines/revert-to-a-snapshot.html
[shared]: https://techdocs.broadcom.com/us/en/vmware-cis/desktop-hypervisors/workstation-pro/26H2/using-vmware-workstation-pro/using-virtual-machines-in-workstation-pro-user-guide/transferring-files-and-text-in-workstation/using-shared-folders/enable-a-shared-folder-for-a-virtual-machine.html
[sound]: https://techdocs.broadcom.com/us/en/vmware-cis/desktop-hypervisors/workstation-pro/26H2/using-vmware-workstation-pro/configuring-virtual-machine-hardware-settings/configuring-sound-card-settings.html
[uninstall]: https://techdocs.broadcom.com/us/en/vmware-cis/desktop-hypervisors/workstation-pro/26H2/using-vmware-workstation-pro/installing-and-using-workstation-pro/uninstalling-workstation-pro/uninstall-workstation-pro-from-a-windows-host.html
[shared-view]: https://techdocs.broadcom.com/us/en/vmware-cis/desktop-hypervisors/workstation-pro/26H2/using-vmware-workstation-pro/using-virtual-machines-in-workstation-pro-user-guide/transferring-files-and-text-in-workstation/using-shared-folders/view-shared-folders-in-a-windows-guest.html
[delete]: https://techdocs.broadcom.com/us/en/vmware-cis/desktop-hypervisors/workstation-pro/26H2/using-vmware-workstation-pro/using-virtual-machines-in-workstation-pro-user-guide/delete-a-virtual-machine.html
