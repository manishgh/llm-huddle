using System.Security.Cryptography;
using System.Text;

namespace LlmHuddle.Core.Caching;

public enum PromptStabilityZone
{
    Zone0FrozenGlobal = 0,
    Zone1PinnedContextPack = 1,
    Zone2AppendOnlySpine = 2,
    Zone3VolatileDelta = 3
}

public sealed record PromptCacheBlock(
    PromptStabilityZone Zone,
    string Label,
    string Content,
    bool Cacheable,
    int EstimatedTokens,
    string CumulativePrefixHash);

public sealed record PromptCompilationRequest
{
    public ReviewContextPolicy? ContextPolicy { get; init; }
    public string? EvidenceBaseRevision { get; init; }
    public string? EvidenceHeadRevision { get; init; }
    public string ProtocolConstitution { get; init; } = DefaultProtocolConstitution;
    public string? RepoArchitectureSummary { get; init; }
    public string? PinnedAdrText { get; init; }
    public IReadOnlyDictionary<string, string>? PinnedReferenceFiles { get; init; }
    public string? CompactedEpochSummary { get; init; }
    public IReadOnlyList<string> AppendOnlyTurnSummaries { get; init; } = [];
    public required string CurrentInstruction { get; init; }
    public string? DiffOrArtifactDelta { get; init; }
    public string? VolatileMetadataFooter { get; init; }

    public const string DefaultProtocolConstitution =
        """
        You are a specialized autonomous engineering agent collaborating over the Cross-Model Relay Protocol (CMRP).
        Follow these invariants strictly:
        1. Treat Architectural Decision Records (ADRs) in the Pinned Context Pack as agreed constraints unless they introduce a concrete security or correctness defect.
        2. Classify review findings strictly as BLOCKING, MAJOR, MINOR, or NIT with exact file paths and line numbers.
        3. Never rewrite working code purely for stylistic preference; focus on correctness, security, concurrency, edge cases, and maintainability.
        4. Keep summaries concise and reference artifact IDs or git diffs instead of repeating unchanged files.
        """;
}

public sealed record CompiledPrompt(
    IReadOnlyList<PromptCacheBlock> Blocks,
    string StablePrefixHash,
    int TotalCacheableTokens,
    int VolatileDeltaTokens)
{
    public int? OutputTokenLimit { get; init; }
    public ReviewEvidenceManifest? EvidenceManifest { get; init; }
    public int TotalEstimatedTokens => TotalCacheableTokens + VolatileDeltaTokens;

    public string RenderSystemPrompt() =>
        string.Join(
            "\n\n",
            Blocks.Where(b => b.Zone is PromptStabilityZone.Zone0FrozenGlobal or PromptStabilityZone.Zone1PinnedContextPack)
                  .Select(b => b.Content));

    public string RenderUserPrompt() =>
        string.Join(
            "\n\n",
            Blocks.Where(b => b.Zone is PromptStabilityZone.Zone2AppendOnlySpine or PromptStabilityZone.Zone3VolatileDelta)
                  .Select(b => b.Content));
}

public static class TokenEstimator
{
    public static int EstimateTokens(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        // Empirically ~3.8 chars/token for source code + markdown
        return Math.Max(1, (int)Math.Ceiling(text.Length / 3.8));
    }

    public static string ComputeSha256Hex(string input)
    {
        var bytes = Encoding.UTF8.GetBytes(input);
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>
    /// Strips volatile git index hashes and diff timestamps so semantically identical patches hit the deduplication cache.
    /// </summary>
    public static string NormalizeUnifiedDiff(string diff)
    {
        if (string.IsNullOrWhiteSpace(diff))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(diff.Length);
        using var reader = new StringReader(diff);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.StartsWith("index ", StringComparison.Ordinal))
            {
                continue;
            }

            if (line.StartsWith("--- ", StringComparison.Ordinal) ||
                line.StartsWith("+++ ", StringComparison.Ordinal))
            {
                var tabIdx = line.IndexOf('\t');
                sb.Append(tabIdx > 0 ? line[..tabIdx] : line).Append('\n');
                continue;
            }

            sb.Append(line.TrimEnd('\r')).Append('\n');
        }

        return sb.ToString().Trim();
    }
}

/// <summary>
/// Compiles prompts in strict Static-to-Dynamic order (Zones 0 -> 1 -> 2 -> 3) so Anthropic explicit cache_control,
/// OpenAI automatic prefix caching, and Google Gemini implicit/explicit context caching achieve maximum KV cache hit rates.
/// </summary>
public static class PromptCacheCompiler
{
    public static CompiledPrompt Compile(PromptCompilationRequest request)
    {
        if (request.ContextPolicy is { } policy)
        {
            if (policy.MaxInputTokens <= 0 || policy.MaxOutputTokens <= 0 || policy.MaxHistoryTurns < 0 || policy.MaxHistoryTokens < 0)
                throw new ArgumentOutOfRangeException(nameof(request), "Review token limits must be positive.");
            var history = policy.HistorySelector.Select(request.AppendOnlyTurnSummaries, policy);
            var kept = history.Count;
            while (true)
            {
                var manifest = new ReviewEvidenceManifest(policy.Version,
                    TokenEstimator.ComputeSha256Hex(NormalizeNewlines(request.DiffOrArtifactDelta ?? "")),
                    NormalizeNewlines(request.DiffOrArtifactDelta ?? "").Length, kept, request.AppendOnlyTurnSummaries.Count - kept, true)
                {
                    BaseRevision = request.EvidenceBaseRevision,
                    HeadRevision = request.EvidenceHeadRevision,
                    MandatoryContextHash = TokenEstimator.ComputeSha256Hex(System.Text.Json.JsonSerializer.Serialize(new
                    {
                        Instruction = NormalizeNewlines(request.CurrentInstruction),
                        Adr = NormalizeNewlines(request.PinnedAdrText ?? ""),
                        References = request.PinnedReferenceFiles?.OrderBy(k => k.Key, StringComparer.Ordinal)
                            .Select(k => new { Path = k.Key.Replace('\\', '/'), Content = NormalizeNewlines(k.Value) }).ToArray()
                    })),
                    ChangedPaths = ExtractChangedPaths(request.DiffOrArtifactDelta ?? ""),
                    IncludedHunks = NormalizeNewlines(request.DiffOrArtifactDelta ?? "").Split('\n')
                        .Count(l => l.StartsWith("@@", StringComparison.Ordinal))
                };
                var footer = (request.VolatileMetadataFooter ?? "") + "\n<evidence_manifest>" +
                    System.Text.Json.JsonSerializer.Serialize(new {
                        manifest.PolicyVersion, manifest.EvidenceHash, manifest.EvidenceCharacters,
                        manifest.FullEvidenceCoverage, manifest.ChangedPaths, manifest.IncludedHunks,
                        manifest.OmittedHunks, manifest.MandatoryContextHash, manifest.BaseRevision, manifest.HeadRevision
                    }) + "</evidence_manifest>";
                var candidate = Compile(request with { ContextPolicy = null,
                    AppendOnlyTurnSummaries = history.Skip(history.Count - kept).ToArray(),
                    // Epoch summaries are optional history too; their unbounded aggregate duplicates explicit constraints.
                    CompactedEpochSummary = null,
                    VolatileMetadataFooter = footer });
                // Include separators and system/user framing in the conservative local estimate.
                if (TokenEstimator.EstimateTokens(candidate.RenderSystemPrompt() + "\n\n" + candidate.RenderUserPrompt()) <= policy.MaxInputTokens)
                    return candidate with { OutputTokenLimit = policy.MaxOutputTokens, EvidenceManifest = manifest };
                if (kept == 0)
                    throw new ReviewContextCapacityException("Complete review evidence and pinned constraints exceed the input budget; human review is required.");
                kept--;
            }
        }
        var blocks = new List<PromptCacheBlock>(4);
        var cumulativeBuilder = new StringBuilder();

        // ZONE 0: Frozen Global Constitution + Deterministic Repo Architecture
        var zone0Sb = new StringBuilder();
        zone0Sb.Append("<cmrp_constitution>\n")
               .Append(NormalizeNewlines(request.ProtocolConstitution).Trim())
               .Append("\n</cmrp_constitution>");

        if (!string.IsNullOrWhiteSpace(request.RepoArchitectureSummary))
        {
            zone0Sb.Append("\n\n<repo_architecture>\n")
                   .Append(NormalizeNewlines(request.RepoArchitectureSummary).Trim())
                   .Append("\n</repo_architecture>");
        }

        AddBlock(blocks, cumulativeBuilder, PromptStabilityZone.Zone0FrozenGlobal, "frozen-global", zone0Sb.ToString(), cacheable: true);

        // ZONE 1: Pinned Epic Context Pack (ADR + deterministically sorted reference files)
        if (!string.IsNullOrWhiteSpace(request.PinnedAdrText) ||
            (request.PinnedReferenceFiles is { Count: > 0 }))
        {
            var zone1Sb = new StringBuilder();
            zone1Sb.Append("<pinned_context_pack>");
            if (!string.IsNullOrWhiteSpace(request.PinnedAdrText))
            {
                zone1Sb.Append("\n<adr>\n")
                       .Append(NormalizeNewlines(request.PinnedAdrText))
                       .Append("\n</adr>");
            }

            if (request.PinnedReferenceFiles is { Count: > 0 })
            {
                foreach (var kv in request.PinnedReferenceFiles.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    zone1Sb.Append("\n<reference_file path=\"")
                           .Append(kv.Key)
                           .Append("\">\n")
                           .Append(NormalizeNewlines(kv.Value))
                           .Append("\n</reference_file>");
                }
            }

            zone1Sb.Append("\n</pinned_context_pack>");
            AddBlock(blocks, cumulativeBuilder, PromptStabilityZone.Zone1PinnedContextPack, "pinned-context", zone1Sb.ToString(), cacheable: true);
        }

        // ZONE 2: Append-Only Thread Spine (Immutable epoch + immutable turn summaries)
        if (!string.IsNullOrWhiteSpace(request.CompactedEpochSummary) ||
            request.AppendOnlyTurnSummaries.Count > 0)
        {
            var zone2Sb = new StringBuilder();
            zone2Sb.Append("<thread_history_spine>");
            if (!string.IsNullOrWhiteSpace(request.CompactedEpochSummary))
            {
                zone2Sb.Append("\n<compacted_epoch>\n")
                       .Append(NormalizeNewlines(request.CompactedEpochSummary).Trim())
                       .Append("\n</compacted_epoch>");
            }

            for (var i = 0; i < request.AppendOnlyTurnSummaries.Count; i++)
            {
                zone2Sb.Append("\n<turn index=\"")
                       .Append(i + 1)
                       .Append("\">\n")
                       .Append(NormalizeNewlines(request.AppendOnlyTurnSummaries[i]).Trim())
                       .Append("\n</turn>");
            }

            zone2Sb.Append("\n</thread_history_spine>");
            AddBlock(blocks, cumulativeBuilder, PromptStabilityZone.Zone2AppendOnlySpine, "append-only-spine", zone2Sb.ToString(), cacheable: true);
        }

        var stablePrefixHash = TokenEstimator.ComputeSha256Hex(cumulativeBuilder.ToString());

        // ZONE 3: Volatile Tail (Current turn instruction, diff delta, timestamps/round metadata)
        var zone3Sb = new StringBuilder();
        zone3Sb.Append("<current_turn_delta>\n")
               .Append(NormalizeNewlines(request.CurrentInstruction).Trim());

        if (!string.IsNullOrWhiteSpace(request.DiffOrArtifactDelta))
        {
            zone3Sb.Append("\n\n<delta_payload>\n")
                   .Append(NormalizeNewlines(request.DiffOrArtifactDelta))
                   .Append("\n</delta_payload>");
        }

        if (!string.IsNullOrWhiteSpace(request.VolatileMetadataFooter))
        {
            zone3Sb.Append("\n\n<turn_metadata>\n")
                   .Append(NormalizeNewlines(request.VolatileMetadataFooter).Trim())
                   .Append("\n</turn_metadata>");
        }

        zone3Sb.Append("\n</current_turn_delta>");
        AddBlock(blocks, cumulativeBuilder, PromptStabilityZone.Zone3VolatileDelta, "volatile-delta", zone3Sb.ToString(), cacheable: false);

        var cacheableTokens = blocks.Where(b => b.Cacheable).Sum(b => b.EstimatedTokens);
        var volatileTokens = blocks.Where(b => !b.Cacheable).Sum(b => b.EstimatedTokens);

        return new CompiledPrompt(blocks, stablePrefixHash, cacheableTokens, volatileTokens);
    }

    private static void AddBlock(
        List<PromptCacheBlock> blocks,
        StringBuilder cumulativeBuilder,
        PromptStabilityZone zone,
        string label,
        string content,
        bool cacheable)
    {
        cumulativeBuilder.Append(content).Append('\n');
        var prefixHash = TokenEstimator.ComputeSha256Hex(cumulativeBuilder.ToString());
        blocks.Add(new PromptCacheBlock(
            zone,
            label,
            content,
            cacheable,
            TokenEstimator.EstimateTokens(content),
            prefixHash));
    }

    private static string NormalizeNewlines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static IReadOnlyList<string> ExtractChangedPaths(string diff)
    {
        var paths = new SortedSet<string>(StringComparer.Ordinal);
        string? source = null;
        foreach (var line in NormalizeNewlines(diff).Split('\n'))
        {
            if (line.StartsWith("--- ", StringComparison.Ordinal)) source = line[4..].Split('\t')[0].Replace('\\', '/');
            if (!line.StartsWith("+++ ", StringComparison.Ordinal)) continue;
            var target = line[4..].Split('\t')[0].Replace('\\', '/');
            if (target != "/dev/null") paths.Add(target);
            if (source is not null && source != "/dev/null" &&
                (target == "/dev/null" || StripSide(source) != StripSide(target))) paths.Add(source);
            source = null;
        }
        return paths.ToList().AsReadOnly();

        static string StripSide(string path) => path.StartsWith("a/", StringComparison.Ordinal) ||
            path.StartsWith("b/", StringComparison.Ordinal) ? path[2..] : path;
    }
}
