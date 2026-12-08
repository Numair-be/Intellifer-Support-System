using Intellifer.Hub.Application;
using Intellifer.Hub.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Intellifer.Hub.Infrastructure.Persistence;

public sealed class EncryptedMailOutbox(HubDbContext db) : IEncryptedMailOutbox
{
    public async Task QueueAsync(string gmailMessageId, IReadOnlyList<MailFile> files, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var key = TextClip.Clip(gmailMessageId, 512);
        if (files.Count == 0 || await db.EncryptedMailFiles.AnyAsync(file => file.GmailMessageId == key, cancellationToken))
            return;

        for (var index = 0; index < files.Count; index++)
        {
            db.EncryptedMailFiles.Add(new EncryptedMailFile
            {
                Id = Guid.NewGuid(),
                GmailMessageId = key,
                FileIndex = index,
                FileName = TextClip.Clip(files[index].FileName, 255),
                ContentType = TextClip.Clip(files[index].ContentType, 128),
                Content = files[index].Data,
                Size = files[index].Data.LongLength,
                CreatedAt = now
            });
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // The same email queued at the same moment.
            db.ChangeTracker.Clear();
        }
    }

    public async Task<IReadOnlyList<EncryptedFileJob>> GetDueAsync(int take, DateTimeOffset now, CancellationToken cancellationToken) =>
        await db.EncryptedMailFiles
            .Where(file => file.State == EncryptedMailFileState.Pending && (file.NextAttemptAt == null || file.NextAttemptAt <= now))
            .OrderBy(file => file.CreatedAt)
            .ThenBy(file => file.FileIndex)
            .Take(take)
            .Select(file => new EncryptedFileJob(file.Id, file.GmailMessageId, file.FileName, file.ContentType, file.Content, file.Attempts))
            .AsNoTracking()
            .ToListAsync(cancellationToken);

    public Task MarkSentAsync(Guid id, ApiAnswer answer, DateTimeOffset now, CancellationToken cancellationToken) =>
        db.EncryptedMailFiles
            .Where(file => file.Id == id)
            .ExecuteUpdateAsync(update => update
                .SetProperty(file => file.State, EncryptedMailFileState.Sent)
                .SetProperty(file => file.ResponseStatus, answer.Status)
                .SetProperty(file => file.Response, answer.Body)
                .SetProperty(file => file.Content, (byte[]?)null)
                .SetProperty(file => file.SentAt, now)
                .SetProperty(file => file.Error, (string?)null)
                .SetProperty(file => file.NextAttemptAt, (DateTimeOffset?)null),
                cancellationToken);

    public Task MarkFailedAsync(Guid id, string error, ApiAnswer? answer, DateTimeOffset? retryAt, CancellationToken cancellationToken) =>
        db.EncryptedMailFiles
            .Where(file => file.Id == id)
            .ExecuteUpdateAsync(update => update
                .SetProperty(file => file.State, retryAt == null ? EncryptedMailFileState.Failed : EncryptedMailFileState.Pending)
                .SetProperty(file => file.Attempts, file => file.Attempts + 1)
                .SetProperty(file => file.Error, error)
                .SetProperty(file => file.ResponseStatus, file => answer == null ? file.ResponseStatus : answer.Status)
                .SetProperty(file => file.Response, file => answer == null ? file.Response : answer.Body)
                .SetProperty(file => file.NextAttemptAt, retryAt),
                cancellationToken);
}
