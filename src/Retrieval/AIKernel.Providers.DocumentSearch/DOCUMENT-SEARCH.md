# Local document search

`AIKernel.Providers.DocumentSearch` supports keyword, vector, and graph search over local UTF-8 Markdown and text, with publication scopes and reproducible citations and excerpts. This example uses the CPU keyword implementation of `IRagSearchProvider`. See [Scoped search](SCOPED-SEARCH.md) for the vector, graph, and reranking configuration.

```csharp
using AIKernel.Abstractions.Providers;
using AIKernel.Providers.DocumentSearch;

IRagSearchProvider search = new LocalDocumentSearchProvider(new DocumentSearchSettings
{
    RootDirectory = "./approved-documents"
});

var hits = await search.SearchAsync("backup retention", topK: 3, cancellationToken: cancellationToken);
foreach (var hit in hits)
    Console.WriteLine($"{hit.Source}  {hit.RawData}");
```

Matching is case- and width-insensitive. ASCII words match at word boundaries and Japanese keywords can match within a line. Separate keywords with spaces. Results are ranked by the fraction of distinct keywords present in the returned excerpt. Ties use the ordinal relative path and then line number. Each result cites one physical line. Long lines are excerpted around a matching keyword.

`Source` is an escaped, root-relative reference such as `policies/backup.md#L12`. `RawData` preserves the cited characters from the file. `Metadata` contains `relative_path`, `line_start`, `line_end`, `column_start`, `column_end`, `document_sha256`, `excerpt_sha256`, and `retrieval_kind`. Lines and columns are 1-based and inclusive. Columns count UTF-16 code units. `document_sha256` hashes the original file bytes and `excerpt_sha256` hashes the UTF-8 encoding of `RawData`. Both use lowercase hex. This allows the host to save and verify the exact retrieved observation for replay.

The defaults inspect at most 2,048 entries and read at most 256 documents, 1 MiB per document, and 16 MiB in total. Settings also limit query length, excerpt length, and the requested result count. A search scans the current corpus and returns an empty list when no line matches. Invalid queries, unreadable corpora, invalid UTF-8, and exceeded limits fail the entire search. Cancellation raises `OperationCanceledException`. Hidden entries and symbolic links or reparse points inside the corpus are skipped. Configure a dedicated directory containing files controlled by the host operator.

For CTG, the host can compare the returned source and document digest with an approved revision, then put `hit.RawData` under a host-owned key in `CouncilEvaluationRequest.InputFacts`. Keep the proposal in its own argument and retain the source fields and digest with the audit record. Mark missing or unapproved evidence as `Unavailable` in `BonsaiCtgEvidenceRequirements`. The retrieval score measures keyword coverage only.

[Published-scope retrieval / 番組・人物・公開版の指定](SCOPED-SEARCH.md)

[Build a searchable knowledge database from your documents](https://github.com/AIKernel-NET/AIKernel.NET/blob/dev/docs/tutorials/local-knowledge-db.md)

## Search a Monolith knowledge index

Construct a `MonolithRagSearchProvider` for each index the host authorizes. Pass a dedicated authenticated `HttpClient` with automatic redirects disabled, a server root ending in a slash, and the index ID. The host owns caller authorization.

```csharp
IRagSearchProvider knowledge = new MonolithRagSearchProvider(
    client, new Uri("http://127.0.0.1:8080/"), "handbook");
var excerpts = await knowledge.SearchAsync("retention", topK: 3, cancellationToken);
```

Each source identifies the index, document and chunk. An optional original source is available in `Metadata["document_source"]`. The excerpt hash covers the UTF-8 bytes returned by Monolith. Use the folder provider when checking an original file's SHA-256. Each request accepts up to ten hits and reads the current index.
