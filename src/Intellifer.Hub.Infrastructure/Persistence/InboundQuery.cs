using Intellifer.Hub.Application;
using Microsoft.EntityFrameworkCore;

namespace Intellifer.Hub.Infrastructure.Persistence;

public sealed class InboundQuery(HubDbContext db) : IInboundQuery
{
    public async Task<IReadOnlyList<ConversationSummary>> ListConversationsAsync(int take, CancellationToken cancellationToken)
    {
        return await db.Conversations
            .OrderByDescending(conversation => conversation.LastInboundAt)
            .Take(take)
            .Select(conversation => new ConversationSummary(
                conversation.Id,
                conversation.Channel,
                conversation.ThreadKey,
                conversation.ParticipantNormalized,
                conversation.Subject,
                conversation.LastInboundAt,
                conversation.Messages.Count,
                conversation.CustomerName,
                conversation.CustomerCompany,
                conversation.CustomerProject,
                conversation.CustomerContactId,
                conversation.PlaneWorkItemId,
                conversation.PlaneSequenceId))
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<EncryptedEmailSummary>> ListEncryptedEmailsAsync(
        int take,
        bool failedOnly,
        CancellationToken cancellationToken)
    {
        var rows = await db.Messages
            .Where(message => message.Encrypted && (!failedOnly || message.DecryptionError != null))
            .OrderByDescending(message => message.ReceivedAt)
            .Take(take)
            .Select(message => new
            {
                message.Id,
                message.ConversationId,
                message.ReceivedAt,
                message.SenderNormalized,
                message.Subject,
                message.DecryptionError,
                Preview = message.Body.Substring(0, Math.Min(message.Body.Length, 300)),
                message.Conversation.CustomerName,
                message.Conversation.CustomerProject,
                message.PlaneState,
                message.PlaneError,
                message.Conversation.PlaneProjectId,
                message.Conversation.PlaneSequenceId,
                message.ExternalMessageId
            })
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        var ids = rows.Select(row => row.ExternalMessageId).ToList();
        var files = (await db.EncryptedMailFiles
                .Where(file => ids.Contains(file.GmailMessageId))
                .OrderBy(file => file.FileIndex)
                .Select(file => new { file.GmailMessageId, file.FileName, file.ContentType, file.Size, file.State, file.ResponseStatus, file.Response, file.Error, file.SentAt })
                .AsNoTracking()
                .ToListAsync(cancellationToken))
            .ToLookup(file => file.GmailMessageId);

        return rows.Select(row => new EncryptedEmailSummary(
                row.Id,
                row.ConversationId,
                row.ReceivedAt,
                row.SenderNormalized,
                row.Subject,
                row.DecryptionError is null,
                row.DecryptionError,
                row.Preview,
                row.CustomerName,
                row.CustomerProject,
                row.PlaneState?.ToString(),
                row.PlaneError,
                row.PlaneProjectId,
                row.PlaneSequenceId,
                files[row.ExternalMessageId]
                    .Select(file => new EncryptedFileResult(
                        file.FileName, file.ContentType, file.Size, file.State.ToString(), file.ResponseStatus, file.Response, file.Error, file.SentAt))
                    .ToList()))
            .ToList();
    }

    public async Task<IReadOnlyList<MessageSummary>?> ListMessagesAsync(
        Guid conversationId,
        int take,
        CancellationToken cancellationToken)
    {
        var exists = await db.Conversations.AnyAsync(conversation => conversation.Id == conversationId, cancellationToken);
        if (!exists)
            return null;

        return await db.Messages
            .Where(message => message.ConversationId == conversationId)
            .OrderBy(message => message.ReceivedAt)
            .Take(take)
            .Select(message => new MessageSummary(
                message.Id,
                message.ExternalMessageId,
                message.SenderNormalized,
                message.Subject,
                message.Body,
                message.HasMedia,
                message.MediaSummary,
                message.ReceivedAt))
            .ToListAsync(cancellationToken);
    }
}
