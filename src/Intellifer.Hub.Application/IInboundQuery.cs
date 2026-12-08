using Intellifer.Hub.Domain;

namespace Intellifer.Hub.Application;

public sealed record ConversationSummary(
    Guid Id,
    ChannelType Channel,
    string ThreadKey,
    string Participant,
    string? Subject,
    DateTimeOffset LastInboundAt,
    int MessageCount,
    string? CustomerName,
    string? CustomerCompany,
    string? CustomerProject,
    int? CustomerContactId,
    Guid? PlaneWorkItemId,
    int? PlaneSequenceId);

public sealed record MessageSummary(
    Guid Id,
    string ExternalMessageId,
    string Sender,
    string? Subject,
    string Body,
    bool HasMedia,
    string? MediaSummary,
    DateTimeOffset ReceivedAt);

/// <summary>An email that arrived encrypted: whether it was decrypted, and what became of it.</summary>
public sealed record EncryptedEmailSummary(
    Guid MessageId,
    Guid ConversationId,
    DateTimeOffset ReceivedAt,
    string Sender,
    string? Subject,
    bool Decrypted,
    string? DecryptionError,
    string Preview,
    string? CustomerName,
    string? CustomerProject,
    string? PlaneState,
    string? PlaneError,
    Guid? PlaneProjectId,
    int? PlaneSequenceId,
    IReadOnlyList<EncryptedFileResult> Files);

/// <summary>A file of an encrypted email and what the API answered.</summary>
public sealed record EncryptedFileResult(
    string FileName,
    string ContentType,
    long Size,
    string State,
    int? ResponseStatus,
    string? Response,
    string? Error,
    DateTimeOffset? SentAt);

public interface IInboundQuery
{
    Task<IReadOnlyList<EncryptedEmailSummary>> ListEncryptedEmailsAsync(int take, bool failedOnly, CancellationToken cancellationToken);

    Task<IReadOnlyList<ConversationSummary>> ListConversationsAsync(int take, CancellationToken cancellationToken);

    Task<IReadOnlyList<MessageSummary>?> ListMessagesAsync(Guid conversationId, int take, CancellationToken cancellationToken);
}
