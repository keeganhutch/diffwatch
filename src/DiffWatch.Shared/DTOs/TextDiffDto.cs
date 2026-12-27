namespace DiffWatch.Shared.DTOs;

public sealed record TextDiffLineDto(
    string Type, // unchanged, deleted or inserted
    string Text,
    List<TextDiffPieceDto>? Words = null); // the specific change

public sealed record TextDiffPieceDto(
    string Type,
    string Text);
