# Local LLM Provider

`chat.local` は AIKernel.Kernel のCPU推論エンジンで応答を生成します。ホストが登録済みのモデルを指定します。以下は Bonsai 1.7B Q1_0 GGUF を使う例です。最初の有効なリクエストで重みを開き、同じinvokerで再利用します。登録したモデルごとにinvokerを1つ保持し、ホスト終了時に破棄してください。

```csharp
using AIKernel.Dtos.Capabilities;
using AIKernel.Providers.LocalLlm;

using var invoker = new LocalLlmInvoker(new LocalLlmSettings
{
    BonsaiModelPath = "/models/Bonsai-1.7B-Q1_0.gguf",
    CpuThreads = 4,
    ContextTokens = 1024,
    MaxPromptCharacters = 4096,
    MaxNewTokens = 128
});

var request = new CapabilityInvocationRequest(
    "example-1", "local-llm", "chat.local",
    new Dictionary<string, string> { ["prompt"] = "一文で挨拶してください。" },
    InputHash: null, ReplayLogHash: null, Metadata: new Dictionary<string, string>());

var result = await invoker.InvokeAsync(request);
Console.WriteLine(result.Succeeded ? result.Metadata["text"] : result.ErrorCode);
```

マニフェスト経由で引数なしのコンストラクターを使う場合は、インスタンス生成前にホストの環境変数 `AIKERNEL_LOCAL_LLM_MODEL_PATH` にモデルファイルのパスを設定してください。`SystemPrompt` はホスト設定です。利用者は `prompt` と、必要に応じてホスト上限以内の `max_new_tokens` を指定できます。省略時の生成上限にはホスト設定を使います。

成功時は `text`、トークン数、`finish_reason`、`cpu_backend` に加え、UTF-8の応答に対するSHA-256を `OutputHash` に返します。本文とハッシュは応答データとして扱い、ログへ保存する項目を決めてください。モデル未登録、ファイルの読み込み失敗や未対応形式、無効な引数、空の応答は失敗として返します。キャンセルは `OperationCanceledException` で通知します。

ローカル埋め込みには `AIKernel.Providers.Embedding` にモデルを登録し、`IEmbeddingRequestProvider` を使用します。このinvokerが `embedding.local` を受け取ると `provider.model_not_registered` を返します。

## 登録先を選び、使用できる状態を確認する

マニフェストの登録 ID は `local-llm`、引数なしの `LocalLlmProvider` の ID は `providers.local-llm` です。直接生成した Provider でも登録 ID を揃えるには、`LocalLlmSettings.ProviderId` に `local-llm` を指定します。環境変数 `AIKERNEL_LOCAL_LLM_MODEL_PATH` を生成時に読むのは引数なしの **LocalLlmInvoker** です。`provider.CreateInvoker()` は Provider に渡した設定を使います。

モデルパスを省略しても `InitializeAsync()` が完了し、`IsAvailableAsync()` は true になります。これは Provider が初期化されたことを表します。この状態で正規の `chat.local` を呼ぶと `provider.model_not_registered` が返ります。パスを指定した場合は初期化時に登録を検査し、例外がホストに伝わることがあります。`ShutdownAsync()` で Provider を停止します。

自動登録には `BonsaiModelPath` に個別のモデルディレクトリ（例 `/models/Qwen/Qwen3-0.6B`）を指定します。ライブラリに対応モデルやリビジョンが複数ある場合は、使いたいもののディレクトリを選びます。重みとトークナイザーを明示的に固定するには、パッケージの `profiles/` から対象に一致する登録ファイルをホストに配置し、そのパスを渡します。

```csharp
var provider = new LocalLlmProvider(new RegisteredLocalLlmSettings
{
    ProviderId = "local-llm",
    BonsaiModelPath = "/models/Qwen/Qwen3-0.6B",
    RegistrationFile = "/etc/aikernel/profiles/qwen3-06b-safetensors.json"
});
await provider.InitializeAsync();
using var invoker = provider.CreateInvoker();
```

| 状況 | 呼び出し元で確認できる結果 |
| --- | --- |
| 呼び出し時にモデル未設定・パスが存在しない、または `embedding.local` を要求 | `provider.model_not_registered` |
| 候補が複数、ピンが不一致、形式未対応、読み取り失敗 | Kernel の登録時には `InvalidDataException`、`NotSupportedException`、I/O 例外などが生じます。Invoker で開く際は `LOCAL_LLM_MODEL_UNAVAILABLE` を返します。 |
| 未登録の GGUF ダイジェスト | Kernel の例外の `Data` に `AIKernel.RejectionCode` と `AIKernel.WeightsSha256` が入ります。ライブラリ内の全候補を拒否した場合は、最初の詳細理由を保持します。Invoker はモデルを開けないことを示す上記コードを返します。 |
| `CHAT.LOCAL` などの未知の操作 ID | `LOCAL_LLM_OPERATION_NOT_SUPPORTED` |
| プロンプト・生成上限・文脈長が無効 | `LOCAL_LLM_INVALID_ARGUMENT` |
| 生成結果が空 | `LOCAL_LLM_EMPTY_OUTPUT` |
| 呼び出し元がキャンセル | `OperationCanceledException` が伝わります。 |

応答の `cpu_backend` は生成に使った CPU カーネルの表示値 `CpuGeneration.CpuBackend` です。アクセラレータの割り当ては Kernel セッションの `ExecutionBackend` で確認します。

## Qwen3-0.6B を使う

同じホスト設定に `onnx/model.onnx` または `model.safetensors` を指定し、付属の設定・トークナイザー・外部重みを元のディレクトリ構造で配置します。組み込み登録が受け付ける版は、FP32 ONNX が `onnx-community/Qwen3-0.6B-ONNX@79346d370dfae34801d26993fda9ae2372900fd0`、SafeTensors が `Qwen/Qwen3-0.6B@c1899de289a04d12100db370d81485cdf75e47ca` です。開いたセッションごとに、一時ディレクトリに約2.4 GBの空き容量が必要です。分割した重みを使う場合は、インデックスと各ファイルのSHA-256を記載したロックファイルを配置し、`RegisteredLocalLlmSettings.RegistrationFile` にホストの登録ファイルを指定します。ロックの書式は Kernel の `docs/local-model-registration-0.3.md` に記載しています。`chat.local` はどの形式でも同じ引数と応答を使います。

## 0.3.0 開発版で SmolLM2 を使う

[照合済みの SmolLM2-135M-Instruct](https://huggingface.co/HuggingFaceTB/SmolLM2-135M-Instruct/tree/12fd25f77366fa6b3b4b768ec3050bf629380bac) から model.safetensors、config.json、generation_config.json、tokenizer.json、tokenizer_config.json、vocab.json、merges.txt、special_tokens_map.json を同じディレクトリに保存します。`AIKERNEL_LOCAL_LLM_MODEL_PATH` に model.safetensors のパスを設定し、`chat.local` を呼び出してください。登録時に Kernel がモデル寸法を読み取り、Llama の計算経路と ChatML トークナイザーを選択します。この版は CPU と FP32 活性化で実行します。英語・日本語とも固定16トークンで Transformers と照合しました。日本語の算数例では、誤答の繰り返しも参照と一致しました。
