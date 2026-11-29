# Published-scope retrieval

The caller authorizes the program, character and publication version. Use a dedicated scoped provider on this path. Keep the catalog in an operator-controlled location outside the document tree and replace it atomically whenever the publication authority changes. Keep durable withdrawals across editions. A catalog read failure, unsupported stage, revision change or source digest mismatch fails the request.

```csharp
var provider = new ScopedDocumentSearchProvider(
    new DocumentSearchSettings { RootDirectory = corpusDirectory },
    manifestPath,
    new QdrantScopedIndex(qdrantClient, queryPointsUri, EmbedQueryAsync),
    new Neo4jScopedGraph(neoClient, transactionCommitUri), reranker);
var result = await provider.SearchAsync(new("桜の合図", new("show", "nano", "v1"), 3,
    RagSearchStages.Vector | RagSearchStages.Graph | RagSearchStages.Rerank), token);
```

Use a trusted HTTP client with credentials, a request timeout and automatic redirection disabled. The query embedding delegate should call the installed E5 provider with query purpose. A JanusGraph installation can use `JanusScopedGraph` with a Gremlin HTTP endpoint supporting parameter bindings. Both graph adapters follow one outgoing `RAG_LINK` hop. The vector adapter uses Qdrant's `/collections/{collection}/points/query` API. Keep application databases and the publication authority private.

The UTF-8 JSON catalog has `editions`, `entries` and `withdrawn` arrays. Edition fields are `program_id`, `character_id`, `publication_version`, `published_volumes` (0–998) and `active`. Each entry has the same three IDs, `state` (published/draft/revoked), `disclosure_volume` (999 withholds), source `path`, one-based `line` and a lowercase `document_sha256` of the complete source file. A withdrawal has `program_id`, `path` and `document_sha256`. It invalidates that source across editions and characters. List every authorized line. Source files must be stable while indexed.

Index writers store the output of `ScopedDocumentSearchProvider.IndexKey(entry)` as `chunk_key`. Qdrant point payloads and graph vertices (`RagChunk`) carry that key and the three scope IDs and `state`. Graph edges carry the same IDs and state. Create keyword payload indexes for these Qdrant fields. The authorization subset is applied to Qdrant's exact search and to both endpoints of each graph edge before limiting. Stale keys drop out immediately. For an existing database, backfill the scope metadata and keys before enabling the adapters. Contents for reranking and citations are read from hash-verified source lines. The default maximum candidate window is 50. Set it within the installed reranker's candidate limit.

Results contain the source excerpt, relative path, line, document and excerpt SHA-256. When reranking is enabled, `Distribution` reports the model identity and raw scores for all candidates entering the reranker. Use Japanese labeled questions to calibrate abstention for that model. A raw score has no probability interpretation.
