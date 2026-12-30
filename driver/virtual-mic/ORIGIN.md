# 仮想マイクの取り込み元と変更履歴

このフォルダー全体（独自の実装とテストを含む）に [Microsoft Public License (MS-PL)](LICENSE) を適用する。元の権利表示を保持し、バイナリ配布時にも権利表示とライセンス全文を同梱する。

## 取り込み元

- [microsoft/Windows-driver-samples の audio/simpleaudiosample](https://github.com/microsoft/Windows-driver-samples/tree/bc620750290b6bd463a8168ade5e54255ab9cac7/audio/simpleaudiosample)
- コミット `bc620750290b6bd463a8168ade5e54255ab9cac7`
- [同リポジトリ直下の LICENSE](https://github.com/microsoft/Windows-driver-samples/blob/bc620750290b6bd463a8168ade5e54255ab9cac7/LICENSE) をこのフォルダー直下に全文収録した。

次のパスはサンプル直下からの相対パスと同じ。ソリューションが参照するプロジェクト一式を取り込み、上流の README と IDE の表示用 .Filters は除いた。

```text
Package/package.VcxProj
SimpleAudioSample.sln
Source/Filters/Filters.vcxproj
Source/Filters/micarray1toptable.h
Source/Filters/micarraytopo.cpp
Source/Filters/micarraytopo.h
Source/Filters/micarraywavtable.h
Source/Filters/minipairs.h
Source/Filters/speakertopo.cpp
Source/Filters/speakertopo.h
Source/Filters/speakertoptable.h
Source/Filters/speakerwavtable.h
Source/Inc/Inc.vcxproj
Source/Inc/NewDelete.h
Source/Inc/basetopo.h
Source/Inc/common.h
Source/Inc/definitions.h
Source/Inc/endpoints.h
Source/Inc/kshelper.h
Source/Inc/mintopo.h
Source/Main/Main.vcxproj
Source/Main/NewDelete.cpp
Source/Main/SimpleAudioSample.inx
Source/Main/SimpleAudioSample.rc
Source/Main/adapter.cpp
Source/Main/basetopo.cpp
Source/Main/common.cpp
Source/Main/mintopo.cpp
Source/Main/minwavert.cpp
Source/Main/minwavert.h
Source/Main/minwavertstream.cpp
Source/Main/minwavertstream.h
Source/Utilities/ToneGenerator.cpp
Source/Utilities/ToneGenerator.h
Source/Utilities/Utilities.vcxproj
Source/Utilities/hw.cpp
Source/Utilities/hw.h
Source/Utilities/kshelper.cpp
Source/Utilities/savedata.cpp
Source/Utilities/savedata.h
```

## 変更履歴

- 第1段階の初回取り込みでは、上記ファイルと LICENSE に変更なし。スピーカーやテスト音の生成もサンプルのままで、仮想マイクとしては未完成。
- 第1段階で [M1 の受け渡し仕様](../../docs/specs/m1-mic-interface.md) に沿って `core/` に制御命令、待ち行列、録音位置と通知の処理を追加し、`tests/` に通常のプログラムで動くテストを追加した。サンプルへの組み込みは第2段階で行う。
- 第2段階の前半（`4030a29`）で、スピーカー用フィルター、再生ストリーム、ファイル保存、正弦波生成とそれらの設定を削除した。録音用バッファーは確保時に全体を、位置更新時に進んだ範囲を無音で埋める。制御デバイスと待ち行列の接続は未実装。
- `e35234b` で `Source/Filters/` の `micarraytopo.cpp` と同名のヘッダーを `mictopo.cpp` と `mictopo.h` に、`micarray1toptable.h` と `micarraywavtable.h` を `mictoptable.h` と `micwavtable.h` に変更した。アレイ固有の情報と音量・ミュートのノードを外し、マイク入力とブリッジを直結した。WaveRT は 48 kHz・モノラル・16 ビット PCM、RAW のみ。モードの指定がなければ RAW として扱う。
- `cc79b0d` でソリューション、INX、RC のファイル名を `SimpleAudioSample` から `HwSoundMixVirtualMic` に変更し、全プロジェクトを x64 に限定した。INF の対象は Windows 11 ビルド 22000 以降。表示名は `HW Sound Mix Virtual Microphone`、提供元は `Harmowood`、ハードウェア ID は `ROOT\HwSoundMixVirtualMic`、サービス名と SYS・INF・CAT の拡張子を除いた名前は `HwSoundMixVirtualMic`。
- [ドライバーのワークフロー](../../.github/workflows/driver.yml) は Debug と Release で、上流のサンプル向け警告抑制を使わずにビルドし、生成した INF に対して InfVerif の Windows Driver 検査と提供元の照合を行う。
- 第2段階の後半（`b4c3ba6` が基点）で、`706e3c9` は長さ0のメモリ操作を避け、停止・再接続・長時間の遅れと入力検査のテストを追加した。
- `86affdb` で [制御デバイス](Source/Main/Control.cpp)と [Fast I/O の振り分け](Source/Main/FastIo.cpp)を追加した。[adapter.cpp](Source/Main/adapter.cpp) でフィルター登録後に受付を始め、所有する FDO の停止・削除でだけ無効化する。Fast I/O で制御デバイス宛てのときは、BOOLEAN は FALSE、NTSTATUS は STATUS_INVALID_DEVICE_REQUEST を返し、void は何もしない。
- `21cd753` で [WaveRT ストリーム](Source/Main/minwavertstream.cpp)に [録音処理](core/Capture.cpp)を組み込んだ。位置、待ち行列の順にロックし、RUN 終了時は両方を放してからタイマーの取り消しとコールバックの完了を待つ。通知番号はフレーム数から求め、[GetReadPacket](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/portcls/nf-portcls-iminiportwavertinputstream-getreadpacket) に区間の先頭サンプルの時刻を返す。高い IRQL で処理する量を制限するため、WaveRT の循環バッファーは最大2秒（192,000 バイト）とした。送信待ち行列の容量は仕様どおり200 ms。
- [PortCls の再構成時の動作](https://learn.microsoft.com/en-us/windows-hardware/drivers/audio/implement-pnp-rebalance-for-portcls-audio-drivers)では、停止したストリームのハンドルが残る場合がある。自動再開は行わず、ストリーム作成時の世代を保持する。停止前のストリームはバッファーの再確保も RUN も拒否する。新しく開いたストリームで録音を開始する。このドライバーは再構成への対応を追加登録していない。
- [導入・削除・復元手順](INSTALL.md)を追加した。CI は上流のビルド結果 CSV で各構成の初回成功も確認する。前半での[使い捨て環境の検証](../../docs/specs/m0-driver-environment.md#github-actionsでの導入と録音)と、後半の確認結果を区別する。後半の `3d62606` は、同じ環境でテスト音の送信と録音（条件16〜21）に合格した。条件22は未判定、23、25と Windows 11 は未確認。条件26は削除と音声デバイスの一覧の復元を確認済みで、元の機器での録音とテスト署名を戻す確認は未実施。
- `3d62606` で、カーネル用のビルドではユーザー用の `stdint.h` を読まず、必要な整数型を [Microphone.h](core/Microphone.h) で定義するようにした。WDK のヘッダーと衝突してビルドが失敗したため。

## 部品だけの検査

リポジトリのルートで実行する。WDK やドライバーの導入は不要。

```sh
g++ -std=c++17 -O2 -Wall -Wextra -Wpedantic -Wconversion -Wsign-conversion -Werror -fno-exceptions -fno-rtti driver/virtual-mic/core/*.cpp driver/virtual-mic/tests/CoreTests.cpp -o mic-tests.out
./mic-tests.out
```

2026-12-27 に Windows ビルド 26300 上の WSL2（Ubuntu 20.04.6、GCC 9.4.0、x64）で確認した。連番の符号付き PCM と模擬時刻を使い、条件1の C++ 側と条件2〜9の14件がすべて合格し、終了コードは期待どおり0。AddressSanitizer と UndefinedBehaviorSanitizer を併用した実行でも同じ結果だった。Windows 上のドライバー動作は未確認。

同日、第2段階後半の部品を同じ環境で再検査し、通常版とサニタイザー併用版で各19件が合格した。追加した条件には、未読区間が1周以上あるときの無音化と番兵の保持、停止・再接続後の欠落数が0であること、一時停止をまたぐ区間の先頭時刻を含む。サニタイザー併用時は上の `-O2` を `-O1 -g -fsanitize=address,undefined -fno-omit-frame-pointer -fno-sanitize-recover=all -no-pie` に置き換える。後半の WDK ビルドと INF 検査は CI で、導入後の条件16〜26は[受け入れ手順](../../docs/specs/m1-acceptance-test.md)で確認する。
