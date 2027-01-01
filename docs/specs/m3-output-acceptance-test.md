# M3 モニター出力と仮想マイクへの出力の受け入れテスト

[#55](https://github.com/harmowood/hw-sound-mix-transfer/issues/55) の[機器を使わない確認条件](m3-output.md#機器を使わない確認条件)1〜12に合格した。2026-12-30、基準コミット `89cb385`、Windows 11 ビルド26300、.NET SDK 10.0.405。製品の単体テストとは別に、既存の受け入れ用の偽時計・機器と新しい再生・通信の代役を使った。

| 検査 | 実測 |
| --- | --- |
| ソリューションのビルド | 警告0、エラー0 |
| Windows 全体 | 914件合格 |
| Linux向け構成をWindowsで実行 | 887件合格。Linux上の動作は今回未確認 |
| 出力関連の反復 | 機器なし106件とWPF 1件が5回連続合格。新規75件、既存32件。失敗・スキップ0 |

## 実行方法

リポジトリ直下で `DOTNET_ROOT` と `dotnet` を同じSDKに合わせる。

```powershell
dotnet build HwSoundMix.slnx
dotnet test HwSoundMix.slnx
dotnet test HwSoundMix.Linux.slnf
1..5 | ForEach-Object {
    "round $_"
    foreach ($project in 'HwSoundMix.M3.Acceptance.Tests','HwSoundMix.M3.Wpf.Acceptance.Tests') {
        dotnet test "tests/$project" --no-build --filter 'FullyQualifiedName~Output' -v:q
        if ($LASTEXITCODE) { throw "failed $project" }
    }
}
```

## 機器なし

[受け入れテスト一式](../../tests/HwSoundMix.M3.Acceptance.Tests/)で合成音だけを使い、イベントで実行順を固定した。実時間の上限は停止しない試験を検出するために使った。番号は設計書の確認条件に対応する。

| 条件 | 操作と判定結果 |
| --- | --- |
| 1 | [復元](../../tests/HwSoundMix.M3.Acceptance.Tests/OutputPresetAcceptanceTests.cs)で同名別ID、大小文字、重複、未検出を比較。旧仮機器・見本と一覧のIDが一致しても作成0回。通常の一意一致では保存した75%の音量を確認。切り離し中に直接再追加した列は直ちに失敗表示となり、終了後も選び直すまで再作成0回 |
| 2 | [一覧と接続](../../tests/HwSoundMix.M3.Acceptance.Tests/OutputConnectionAcceptanceTests.cs)で現在の対応先だけを採用。過去の対応、照会失敗、機器なし、取り外し、版違い、使用中、アクセス拒否、形式非対応を区別。確認中の接続0回、失敗時も耳の停止0回 |
| 3 | [経路](../../tests/HwSoundMix.M3.Acceptance.Tests/OutputRoutingTests.cs)に500、700、1,100、1,700 Hzを入力。確認から送信、［聴］、行・列・マスのミュート、選び直し、送信停止を操作。選択前と消音後は0。非選択の第4音だけを消した対照と耳のfloat・送信用に変換したPCMが全サンプル一致 |
| 4 | [再生](../../tests/HwSoundMix.M3.Acceptance.Tests/OutputRenderTests.cs)で共有モード・変換フラグ、空き0、1、239、480、721、容量0、不正残量、開始準備・取得・返却の失敗を検査。左右と連番が一致し非有限値は0。空き超過・未記入・別スレッド返却は0件 |
| 5 | 各90,000周期（15分相当）の連番を検査。同速は初期蓄積後の欠落・破棄0。+200 ppmは不足分が無音、−200 ppmは4,800超過時に最新960から再開。補充中断99 msは端数維持、100 msは破棄 |
| 6 | [仮想マイク](../../tests/HwSoundMix.M3.Acceptance.Tests/OutputMicTests.cs)で実長と各応答欄を個別に変更。不正応答後の書き込み0回。初回無音、録音待機中の音の破棄、137フレームの部分受理後のPCM連番、録音番号変更での停止、消費停滞1秒での失敗を確認 |
| 7 | [登録合図](../../tests/HwSoundMix.M3.Acceptance.Tests/OutputLifecycleTests.cs)の前・保留中・後、再生領域の取得後・充填後・返却中、部分受理中に取消。未確定は0フレーム返却、合図解放1回。例外時も許可の残数0。[停止試験](../../tests/HwSoundMix.M3.Acceptance.Tests/RecoveryStopTests.cs)で許可と終了の回数も照合 |
| 8 | 採用前の書き込み・ピーク0、統計は初期値。719フレームの旧入力と無入力行を用い、通常と周期飛びで旧音を0にした対照と一致。新音が届き、停止中のFlushで位置は不変。再開時に旧合図は無効 |
| 9 | 再生通知なし・連発の満杯状態で100 msごとに確認。進行後999 msは継続、1秒で失敗。無効化・録音終了で喪失。[喪失試験](../../tests/HwSoundMix.M3.Acceptance.Tests/RecoveryLossTests.cs)で既定変更・同じID復帰・旧結果での自動切り替えなし |
| 10 | [期限](../../tests/HwSoundMix.M3.Acceptance.Tests/RecoveryDeadlineTests.cs)と[電源](../../tests/HwSoundMix.M3.Acceptance.Tests/RecoveryPowerTests.cs)で4,999 ms、5秒、期限後、重複停止、遅い終了、復帰のみと重複通知を検査。未確認の同一機器の再作成・自動再開0回 |
| 11 | [既存の直接計数29件](../../tests/HwSoundMix.M3.Acceptance.Tests/RecoveryOutputRegistrationTests.cs)を再実行。キューからエンジン参照・スロット・世代を特定。対象の解除入口と成功は各1回、未登録・対象外は0回。意図的な失敗は入口1回、成功0回と全体エラー。再開、スロット再使用、エンジン交換を含む |
| 12 | 準備後1,000回の耳のキュー読み出し・ステレオ変換と仮想マイクの補充で、各実行スレッドの管理ヒープ割り当て0バイト。準備・受け手待ち・動作中にPollを保留し送信停止、全停止、削除を実施。停止列はStopped/None、削除列は消失。旧Pollで表示・新登録が戻らない |

初回の条件1で旧仮機器・見本の誤割り当て2件、条件2で異なる失敗理由が同じ表示になる3件を検出した。[PR #73](https://github.com/harmowood/hw-sound-mix-transfer/pull/73) と [PR #74](https://github.com/harmowood/hw-sound-mix-transfer/pull/74) の反映後、該当する8件と7件は全件合格した。

## Windows 画面

[WPFのSTA試験](../../tests/HwSoundMix.M3.Wpf.Acceptance.Tests/OutputWindowTests.cs)で見本タイトルとバッジ、機器選択時・アプリ音を聴く際の重なり回避案内を確認した。合成した画面状態を適用し、準備中から受け手待ち、動作中への表示変更と待機表示の消去、UI Automationの名前と通知文を検査した。実際のスクリーンリーダーによる発声と本人による操作は未確認。

## 実機未確認


[本人と実機で確認すること](m3-output.md#本人と実機で確認すること)は未実施。本人了承後に48 kHz・44.1 kHzの再生、重なり解消、抜去と再接続、#12完了後の仮想マイクの受け手の開始順・停止・再開と強制終了、両出力の停止・復帰、15分運転と負荷時の遅延・残音を確認する。
