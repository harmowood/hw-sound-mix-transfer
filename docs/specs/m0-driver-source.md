# M0 仮想マイクの土台とライセンス

[開発計画](../development-plan.md) · [M0 ドライバー開発環境](m0-driver-environment.md) · 決定日 2026-12-27

**決定**　Microsoftの公式サンプル `audio/simpleaudiosample` のコードを取り込んで仮想マイクの土台にする。SysVADは参考にとどめ、コードを取り込まない。利用者本人が決定した。[#7](https://github.com/harmowood/hw-sound-mix-transfer/issues/7)

**状態**　ソースとライセンスを原文で確認した段階。未変更のsimpleaudiosampleは[GitHub Actionsでビルドできた](m0-driver-environment.md#github-actionsでのビルド)。コードの取り込みと動作の確認は未実施。Museの調査をClaude Codeが原文と照合した。確認したのは `microsoft/Windows-driver-samples` のコミット `bc620750290b6bd463a8168ade5e54255ab9cac7`。

## 選んだ理由

| | SysVAD | simpleaudiosample |
| --- | --- | --- |
| C++の全行数 | 67,213 | 15,351 |
| マイク用に残す候補 | 約24,800行 | 約13,100行（単純合計） |
| Bluetooth・USB・AudioModule・キーワード検出・APO | あり | なし |

- simpleaudiosampleはスピーカー1つとマイクアレイ1つだけの構成 [1]。SysVADより、外す機能が少ない。
- ドライバーの定型部分を一から書くより、不具合の危険が小さい。
- 参考にするだけでも、似たコードになれば派生物とみなされるおそれは残る。

## 取り込むときに守る条件

1. ドライバーを専用フォルダーに分け、全体をMS-PLにする。ミキサーと画面はMITの別プログラムとする。
2. MS-PL全文を同梱し、元の権利表示を消さない。
3. 取り込み元のURL、コミット、ファイル名、変更点を記録する。表示がないファイルも同じ扱い。
4. 日英のREADMEに適用範囲を書く。
5. バイナリ配布にもMS-PL全文と権利表示を付ける（全文同梱を条文が求めるのはソース配布だけだが、安全側に倒す）。
6. 製品名や発行者名にMicrosoftの名前を使わない。

独自に書いたミキサーと画面はMITのまま。無保証であることと、MS-PLが及ぶ範囲の解釈はリスクとして残る。この整理は法律の専門家の判断ではない。

## MS-PLの該当箇所

ルートの `LICENSE` [2] が両方のサンプルに当てはまる。サンプル専用のLICENSEはない。

| 条項 | 行 | 内容 |
| --- | --- | --- |
| 2(A)(B) | 15〜16 | 著作権と特許の無償の許諾。第3条が条件 |
| 3(A) | 19 | 名前、ロゴ、商標の使用権はない |
| 3(B) | 20 | 特許で貢献者を訴えると、その貢献者から受けた特許の許諾が終わる |
| 3(C) | 21 | 一部でも配布するなら、元の権利表示をすべて残す |
| 3(D) | 22 | ソースはMS-PLのまま全文を付けて配布する。バイナリはMS-PLに適合するライセンスで配布する |
| 3(E) | 23 | 無保証 |

simpleaudiosampleの `.cpp` と `.h` で著作権表示がないのは `Source/Main/minwavertstream.cpp` だけ。ほかにはMicrosoftの表示がある。

## 取り込み後に要る編集

- `minipairs.h` と `adapter.cpp` からスピーカーを外す。
- マイクは48kHz・32bit・2ch・RAWだけなので、必要な形式を足す。
- マイク入力には正弦波が入る（`minwavertstream.cpp` 1333〜1336、1416行目）。最初に無音へ置き換える。
- アプリから音声を受け取る口は、主要ソースを検索した範囲では見つからない。自作の見込み。

## SysVADを参考にするときの注意

- `APO/`、キーワード検出、Bluetooth、USB、A2DP、スピーカー、HDMI、SPDIFは仮想マイクには不要。WILを使うのも `APO/` だけ。
- マイクに関係するのは `TabletAudioSample/micintopo.cpp`、`micintoptable.h`、`micinwavtable.h`、`minipairs.h` の `MicIn` 部分と、`EndpointsCommon/` のWaveRT・Topology。
- コードを写す必要が出たら、上の「取り込むときに守る条件」に従い、この資料の決定を見直す。

## 未確認事項

- simpleaudiosampleの動作。マイク1本に削った状態でのビルドと動作。
- 別の枠組み（ACX）を使う `audio/Acx` が土台に向くか。

## 出典

1. [simpleaudiosampleのREADME](https://github.com/microsoft/Windows-driver-samples/blob/bc620750290b6bd463a8168ade5e54255ab9cac7/audio/simpleaudiosample/README.md#L15)
2. [Windows-driver-samplesのLICENSE](https://github.com/microsoft/Windows-driver-samples/blob/bc620750290b6bd463a8168ade5e54255ab9cac7/LICENSE)
3. [SysVADのソース](https://github.com/microsoft/Windows-driver-samples/tree/bc620750290b6bd463a8168ade5e54255ab9cac7/audio/sysvad)
