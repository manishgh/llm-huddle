using System.Text.Json;

namespace LlmHuddle.Core.Protocol;

internal sealed record AutomatedReviewResponse(string? Summary, bool DisputeArchitecture, AutomatedReviewResponse.Finding?[]? Findings)
{
    internal sealed record Finding(string? Severity, string? Category, string? FilePath,
        int? StartLine, int? EndLine, string? Description, string? SuggestedFix);

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false
    };

    public static AutomatedReviewResponse? Parse(string raw)
    {
        var json = raw.Trim();
        if (json.StartsWith("```", StringComparison.Ordinal))
        {
            var headerEnd = json.IndexOf('\n');
            if (headerEnd < 0 || !json.EndsWith("\n```", StringComparison.Ordinal) ||
                json[..headerEnd].TrimEnd().ToLowerInvariant() is not ("```" or "```json"))
                return null;
            json = json[(headerEnd + 1)..^3].Trim();
        }

        try
        {
            var response = JsonSerializer.Deserialize<AutomatedReviewResponse>(json, Options);
            if (response?.Findings is null || response.Findings.Any(f => f is null ||
                string.IsNullOrWhiteSpace(f.Description) ||
                !Enum.GetNames<FindingSeverity>().Contains(f.Severity, StringComparer.OrdinalIgnoreCase)))
                return null;
            return response;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public IReadOnlyList<ReviewFinding> ToFindings() =>
        Findings!.Select(item =>
        {
            var finding = item!;
            return new ReviewFinding(Guid.NewGuid().ToString("N")[..10],
                Enum.Parse<FindingSeverity>(finding.Severity!, ignoreCase: true),
                finding.Category ?? "general", finding.FilePath, finding.StartLine, finding.EndLine,
                finding.Description!, finding.SuggestedFix);
        }).ToList();
}
