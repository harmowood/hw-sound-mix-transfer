# M2 取得から出力までの受け入れテスト

[#36](https://github.com/harmowood/hw-sound-mix-transfer/issues/36) の機器を使わない範囲。2026-12-27、Windows 11（ビルド26300）、.NET SDK 10.0.405 で `dotnet test tests/HwSoundMix.M2.Acceptance.Tests` の8件に合格した。

偽の取得元2つから [AudioCapture](m2-capture.md)、[MixEngine](m2-engine.md)、出力の待ち行列2つを通す。48 kHz の合成音（500、700、1,100 Hz）を使い、偽の時計で10 msずつ進め、[合成の仕様](m2-mixer.md)に従って各ブロックの480サンプルを照合した。確認用プログラム欄は[設計書に記録された Windows での合成音の試験](m2-engine.md)を示す。今回の実行には含めていない。

| 完了条件 | 今回のテストと結果 | 確認用プログラム（既存） | 本人の確認が残る範囲 |
| --- | --- | --- | --- |
| 1 選んだ音だけ届く | `SelectedMix` で一方は2音の和、他方は700 Hzだけと一致 | 15 選択音と選択外の音の差が40 dB以上 | 実際のアプリとマイクでの漏れ |
| 2 選ぶまで無音 | `Unselected` で両出力が全て0。`ReplacedSlots` で再登録後に選択を引き継がない | 17 再開して選ぶまで無音 | 実出力の初回接続と再接続 |
| 3 他の経路を止めない | `LostAndRestarted` で取得喪失と再開、`StalledReader` で1秒間読み取りを止めても、他方は毎回700 Hzと一致 | 16 子プロセス終了後も他の音が続く | 実機の抜去、出力の停止 |
| 4 再開後に前の音を出さない | `OverlappingRestart` で停止処理中に再開を要求。停止前の500 Hzと停止中の700 Hzは該当出力に残らず、再開後の1,100 Hzが届いた | 17 経路を消して再開し、再選択。停止中の音の識別は対象外 | 仮想マイクを含む停止と再開 |
| 5 音声処理を妨げない | `SteadyStateAllocation` で準備後1,000ブロックの取得1本と合成の管理ヒープ確保は各0バイト。処理ループのコードを読み、ファイル書き込み、通信、画面待ちがないことを確認 | 直接の測定なし | 実機と画面の接続後に再確認 |
| 6 間隔の乱れと遅れを記録 | `DelayBoundary` で19 ms遅れは飛ばさず追いつき、20 ms遅れは2ブロック飛ばした。復帰後は最新0 ms、最大20 ms | 18 通常時と負荷時に各7秒、飛ばした数は0。最大遅れと無音フレーム数を表示 | 長時間のずれ、省電力時の音切れ、機器を含む遅延 |

## 音の取得（[#32](https://github.com/harmowood/hw-sound-mix-transfer/issues/32)）

同じ環境で6件を追加した。偽の取得元で検査できるのは、Windows が対象ごとに音を渡した後の処理。Windows 側の対象選択はコードと[取得の設計書にある試作・確認用プログラムの記録](m2-capture.md)で照合した。今回、機器は開いていない。

| 完了条件 | 今回の確認 | 既存の試作・確認用プログラム | 本人の確認が残る範囲 |
| --- | --- | --- | --- |
| 1 OS、子プロセス、形式 | 資料のみ照合。下記参照 | 試作で48 kHz浮動小数点と44.1 kHz整数を開けた。14で開始後に起動した子の音を確認 | マイクのチャンネル数・周波数の変換 |
| 2 選んだアプリだけ | `SeparateStreams` で500 Hzと700 Hzを別々のキューから読み、各1,920サンプルが元の音と一致 | 13で選択音と他の音の差が40 dB以上 | 通話アプリ、ブラウザとその子孫 |
| 3 選ぶまで取得しない | `RoutingDoesNotStartCapture` で経路を設定しても取得の `Start` 前は生成・オープン各0回、出力は無音 | 直接の確認なし | 画面からの選択前の状態 |
| 4 喪失・エラーの影響 | `IsolatedFailure` でアプリ終了と機器無効は `Lost`、一般エラーは `Failed`。各1回だけ開閉し、停止後も理由を保持。他方は700 Hzを出力。#36の `LostAndRestarted` も参照 | 15・17で同名の別プロセスと起動時刻違い、20で無効な機器指定を確認 | USBマイク抜去と既定機器の変更 |
| 5 停止・再開 | `RestartDuringClose` で終了処理中に再開を要求。停止時にキューが無音になり、再開後は700 Hzだけ。#36の `OverlappingRestart` も参照 | 16で旧音が新音より40 dB以上小さい | 実機での再開 |
| 6 音声スレッド | 取得ループとWindows側の処理にファイル書き込み、通信、重いログ、画面待ちがないことをコードで確認。管理ヒープの測定は#36の `SteadyStateAllocation` を参照 | 直接の測定なし | 画面接続後の再確認 |
| 7 機器不要のテスト | 既存の取得単体テスト12件と、偽の取得元を使う受け入れテスト14件が合格 | 対象外 | なし |

[公式サンプル](https://learn.microsoft.com/en-us/samples/microsoft/windows-classic-samples/applicationloopbackaudio-sample/)はビルド20348以降、[APIの説明](https://learn.microsoft.com/en-us/windows/win32/api/mmdeviceapi/nf-mmdeviceapi-activateaudiointerfaceasync)は20438以降と記載し、設計対象のWindows 11は両方を満たす。[対象の子も含める指定](https://learn.microsoft.com/en-us/windows/win32/api/audioclientactivationparams/ne-audioclientactivationparams-process_loopback_mode)と、[必要に応じてチャンネル数と周波数を変換する指定](https://learn.microsoft.com/en-us/windows/win32/coreaudio/audclnt-streamflags-xxx-constants)を照合した。モノラル化はアプリ側で行う。実装ではマイクを機器IDで開き、アプリはプロセスIDと起動時刻を照合する。
