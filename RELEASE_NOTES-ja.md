# AIKernel.Providers リリースノート

[English](RELEASE_NOTES.md)

## 0.3.1

Distributed、Flux、Flux.Cuda、Image は、0.3.0 の統合作業に先立って確定した配布セットです。Flux、Flux.Cuda、Image は別途確定した AIKernel.Contracts.Images 0.3.1 を参照します。

## 0.3.0

- **Standard** の `FileSystemProviderBase.OpenSessionAsync(IVfsCredentials)` の戻り型は `Task<IVfsSessionHandle>` です。旧署名でコンパイルした呼び出し側や派生Providerは再ビルドし、読み取り・書き込みは必要な能力インターフェースを確認してから実行してください。
- **DocumentSearch** は Markdown とテキストを対象に、公開範囲を指定したキーワード・ベクトル・グラフ検索、出典・抜粋、再ランキング結果を提供します。
- **Embedding、Reranker、Stt** は共有の要求契約を使い、CPUでテキストのベクトル化、順位付け、WAV文字起こしを行います。
- **LocalLlm** は AIKernel.Kernel に登録したモデルを使います。導入は[パッケージの手順](src/Llm/LocalLlmProvider/docs/README.md)を参照してください。

## 0.1.4

標準 Provider に認証付き HTTP と MCP Streamable HTTP、複数サーバーの接続管理を追加しました。サンプルでは MCP で保存したメモを同じ ID で HTTP から取得できます。[起動と試験手順](samples/DistributedApplication/README.md)

個別公開されたモジュールの版は[パッケージ導入ガイド](https://aikernel.net/docs/operations/PACKAGE_INSTALLATION_GUIDE-jp/)で確認できます。

## 0.1.3

- 公式 Provider パッケージを AIKernel.NET・Core・Control の 0.1.3 に揃えます。接続先、ドライバー、任意のネイティブランタイムは Core の外に置きます。
- `aikernel-providers` の同梱検証には Compute を含め、対応する DLL の読み込みと Provider の登録を確認します。CUDA のネイティブ実行は利用側が明示的に有効化します。

## 0.1.2

**2026年6月16日 - Provider substrate package line。**

AIKernel.Providers 0.1.2 は、AIKernel.NET / AIKernel.Core 0.1.2 に揃えた provider substrate と runtime-configurable provider family を公開します。

- provider substrate、standard、audio、compute、perception、council、chat、local LLM、Microsoft AI、CUDA descriptor、dynamic pipeline package を公開します。
- Providers は SDK wrapper ではなく capability adapter として維持します。
- deterministic router と manifest behavior を維持します。
- 同期 Python wrapper 資料を 0.1.2 release flow で公開します。
