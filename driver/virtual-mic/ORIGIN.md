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

## 部品だけの検査

リポジトリのルートで実行する。WDK やドライバーの導入は不要。

```sh
g++ -std=c++17 -O2 -Wall -Wextra -Wpedantic -Wconversion -Wsign-conversion -Werror -fno-exceptions -fno-rtti driver/virtual-mic/core/*.cpp driver/virtual-mic/tests/CoreTests.cpp -o mic-tests.out
./mic-tests.out
```

2026-12-27 に Windows ビルド 26300 上の WSL2（Ubuntu 20.04.6、GCC 9.4.0、x64）で確認した。連番の符号付き PCM と模擬時刻を使い、条件1の C++ 側と条件2〜9の14件がすべて合格し、終了コードは期待どおり0。AddressSanitizer と UndefinedBehaviorSanitizer を併用した実行でも同じ結果だった。Windows 上のドライバー動作は未確認。
