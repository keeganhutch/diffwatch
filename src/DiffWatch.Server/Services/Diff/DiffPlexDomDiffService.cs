using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DiffPlex;
using DiffPlex.DiffBuilder;
using DiffPlex.DiffBuilder.Model;
using DiffWatch.Shared.DTOs;

namespace DiffWatch.Server.Services.Diff;

// normalizes extracted DOM text and builds a line/word diff JSON payload using DiffPlex
public sealed partial class DiffPlexDomDiffService : IDomDiffService
{
    private const int MaxSummaryLines = 20;
    private const int MaxSummaryChars = 1500;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    public string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var unifiedNewlines = text.Replace("\r\n", "\n", StringComparison.Ordinal)
                                  .Replace("\r", "\n", StringComparison.Ordinal);

        var rawLines = unifiedNewlines.Split('\n');
        var normalizedLines = new List<string>(rawLines.Length);

        foreach (var rawLine in rawLines)
        {
            var collapsed = WhitespaceRegex().Replace(rawLine, " ").Trim();
            if (collapsed.Length > 0)
            {
                normalizedLines.Add(collapsed);
            }
        }

        return string.Join('\n', normalizedLines);
    }

    public TextDiffResult Compare(string? baselineText, string? currentText)
    {
        var normalizedOld = Normalize(baselineText);
        var normalizedNew = Normalize(currentText);

        if (string.Equals(normalizedOld, normalizedNew, StringComparison.Ordinal))
        {
            return new TextDiffResult(HasChanges: false, DiffJson: null, SummaryExcerpt: null);
        }

        var builder = new SideBySideDiffBuilder(new Differ());
        var model = builder.BuildDiffModel(normalizedOld, normalizedNew, ignoreWhitespace: false);

        var lines = new List<TextDiffLineDto>();
        var count = Math.Max(model.OldText.Lines.Count, model.NewText.Lines.Count);

        for (var i = 0; i < count; i++)
        {
            var oldLine = i < model.OldText.Lines.Count ? model.OldText.Lines[i] : null;
            var newLine = i < model.NewText.Lines.Count ? model.NewText.Lines[i] : null;

            if (oldLine?.Type == ChangeType.Unchanged && newLine?.Type == ChangeType.Unchanged)
            {
                lines.Add(new TextDiffLineDto(
                    Type: "unchanged",
                    Text: newLine.Text));
                continue;
            }

            if (oldLine?.Type == ChangeType.Modified || newLine?.Type == ChangeType.Modified)
            {
                if (oldLine is not null && oldLine.Type != ChangeType.Imaginary)
                {
                    lines.Add(new TextDiffLineDto(
                        Type: "deleted",
                        Text: oldLine.Text,
                        Words: MapWordPieces(oldLine.SubPieces)));
                }

                if (newLine is not null && newLine.Type != ChangeType.Imaginary)
                {
                    lines.Add(new TextDiffLineDto(
                        Type: "inserted",
                        Text: newLine.Text,
                        Words: MapWordPieces(newLine.SubPieces)));
                }

                continue;
            }

            if (oldLine is not null && oldLine.Type != ChangeType.Imaginary)
            {
                lines.Add(new TextDiffLineDto(
                    Type: "deleted",
                    Text: oldLine.Text));
            }

            if (newLine is not null && newLine.Type != ChangeType.Imaginary)
            {
                lines.Add(new TextDiffLineDto(
                    Type: "inserted",
                    Text: newLine.Text));
            }
        }

        var diffJson = JsonSerializer.Serialize(lines, JsonOptions);
        var summaryExcerpt = BuildSummaryExcerpt(lines);

        return new TextDiffResult(HasChanges: true, DiffJson: diffJson, SummaryExcerpt: summaryExcerpt);
    }

    private static List<TextDiffPieceDto>? MapWordPieces(List<DiffPiece> subPieces)
    {
        if (subPieces is null || subPieces.Count == 0)
        {
            return null;
        }

        var result = new List<TextDiffPieceDto>(subPieces.Count);
        foreach (var piece in subPieces)
        {
            if (piece.Type == ChangeType.Imaginary)
            {
                continue;
            }

            var type = piece.Type switch
            {
                ChangeType.Deleted => "deleted",
                ChangeType.Inserted => "inserted",
                ChangeType.Modified => "inserted",
                _ => "unchanged"
            };

            result.Add(new TextDiffPieceDto(type, piece.Text));
        }

        return result.Count == 0 ? null : result;
    }

    public static string? BuildSummaryExcerptFromJson(string? diffJson)
    {
        if (string.IsNullOrWhiteSpace(diffJson))
        {
            return null;
        }

        try
        {
            var lines = JsonSerializer.Deserialize<List<TextDiffLineDto>>(diffJson, JsonOptions);
            return lines is null ? null : BuildSummaryExcerpt(lines);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? BuildSummaryExcerpt(List<TextDiffLineDto> lines)
    {
        var changedLines = new List<string>();
        foreach (var line in lines)
        {
            if (line.Type == "deleted")
            {
                changedLines.Add($"- {line.Text}");
            }
            else if (line.Type == "inserted")
            {
                changedLines.Add($"+ {line.Text}");
            }
        }

        if (changedLines.Count == 0)
        {
            return null;
        }

        var sb = new StringBuilder();
        var included = 0;

        foreach (var entry in changedLines)
        {
            if (included >= MaxSummaryLines)
            {
                break;
            }

            var extraLength = included == 0 ? entry.Length : entry.Length + 1;
            if (included > 0 && sb.Length + extraLength > MaxSummaryChars)
            {
                break;
            }

            if (included > 0)
            {
                sb.Append('\n');
            }

            if (entry.Length > MaxSummaryChars)
            {
                sb.Append(entry, 0, MaxSummaryChars);
            }
            else
            {
                sb.Append(entry);
            }

            included++;
        }

        var remaining = changedLines.Count - included;
        if (remaining > 0)
        {
            sb.Append($"\n... (+{remaining} more lines)");
        }

        return sb.ToString();
    }
}
