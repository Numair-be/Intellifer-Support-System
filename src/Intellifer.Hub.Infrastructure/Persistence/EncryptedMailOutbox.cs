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

    public async Task<IReadOnlyList<EncryptedUploadJob>> GetDueAsync(int take, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // The emails due first, then every waiting file of those emails: they are sent together.
        var emails = await db.EncryptedMailFiles
            .Where(file => file.State == EncryptedMailFileState.Pending && (file.NextAttemptAt == null || file.NextAttemptAt <= now))
            .GroupBy(file => file.GmailMessageId)
            .OrderBy(group => group.Min(file => file.CreatedAt))
            .Select(group => group.Key)
            .Take(take)
            .ToListAsync(cancellationToken);
        if (emails.Count == 0)
            return [];

        var files = await db.EncryptedMailFiles
            .Where(file => emails.Contains(file.GmailMessageId) && file.State == EncryptedMailFileState.Pending)
            .OrderBy(file => file.FileIndex)
            .Select(file => new { file.GmailMessageId, file.Id, file.FileName, file.ContentType, file.Content, file.Attempts })
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        return files
            .GroupBy(file => file.GmailMessageId)
            .OrderBy(group => emails.IndexOf(group.Key))
            .Select(group => new EncryptedUploadJob(
                group.Key,
                group.Select(file => new EncryptedFile(file.Id, file.FileName, file.ContentType, file.Content)).ToList(),
                group.Max(file => file.Attempts)))
            .ToList();
    }

    public Task MarkSentAsync(string gmailMessageId, ApiAnswer answer, DateTimeOffset now, CancellationToken cancellationToken) =>
        Pending(gmailMessageId)
            .ExecuteUpdateAsync(update => update
                .SetProperty(file => file.State, EncryptedMailFileState.Sent)
                .SetProperty(file => file.ResponseStatus, answer.Status)
                .SetProperty(file => file.Response, answer.Body)
                .SetProperty(file => file.Content, (byte[]?)null)
                .SetProperty(file => file.SentAt, now)
                .SetProperty(file => file.Error, (string?)null)
                .SetProperty(file => file.NextAttemptAt, (DateTimeOffset?)null),
                cancellationToken);

    public Task MarkFailedAsync(string gmailMessageId, string error, ApiAnswer? answer, DateTimeOffset? retryAt, CancellationToken cancellationToken)
    {
        var state = retryAt is null ? EncryptedMailFileState.Failed : EncryptedMailFileState.Pending;
        var clipped = TextClip.Clip(error, 1_000);
        return answer is null
            ? Pending(gmailMessageId).ExecuteUpdateAsync(update => update
                .SetProperty(file => file.State, state)
                .SetProperty(file => file.Attempts, file => file.Attempts + 1)
                .SetProperty(file => file.Error, clipped)
                .SetProperty(file => file.NextAttemptAt, retryAt),
                cancellationToken)
            : Pending(gmailMessageId).ExecuteUpdateAsync(update => update
                .SetProperty(file => file.State, state)
                .SetProperty(file => file.Attempts, file => file.Attempts + 1)
                .SetProperty(file => file.Error, clipped)
                .SetProperty(file => file.ResponseStatus, answer.Status)
                .SetProperty(file => file.Response, answer.Body)
                .SetProperty(file => file.NextAttemptAt, retryAt),
                cancellationToken);
    }

    public async Task<EncryptedUploadResult?> GetResultAsync(string gmailMessageId, CancellationToken cancellationToken)
    {
        var files = await db.EncryptedMailFiles
            .Where(file => file.GmailMessageId == gmailMessageId)
            .OrderBy(file => file.FileIndex)
            .Select(file => new { file.State, file.ResponseStatus, file.Response, file.Error })
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        if (files.Count == 0)
            return null;

        // The files of an email are sent together, so they share one state; a pending or failed one decides.
        var deciding = files.FirstOrDefault(file => file.State == EncryptedMailFileState.Pending)
            ?? files.FirstOrDefault(file => file.State == EncryptedMailFileState.Failed)
            ?? files[0];
        return new EncryptedUploadResult(deciding.State.ToString(), deciding.ResponseStatus, deciding.Response, deciding.Error);
    }

    private IQueryable<EncryptedMailFile> Pending(string gmailMessageId) =>
        db.EncryptedMailFiles.Where(file => file.GmailMessageId == gmailMessageId && file.State == EncryptedMailFileState.Pending);
}
