namespace DiffWatch.Shared.DTOs;

public sealed record TestEmailResponse(
    string RecipientEmail,
    string Message,
    DateTimeOffset SentAt);
