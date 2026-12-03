using Intellifer.Hub.Application;
using Intellifer.Hub.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Intellifer.Hub.Infrastructure.Persistence;

public sealed class InsightReportStore(HubDbContext db) : IInsightReportStore
{
    public async Task<bool> AddAsync(InsightReportDraft report, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (await db.InsightReports.AnyAsync(
                stored => stored.ReportId == report.ReportId && stored.Resend == report.Resend,
                cancellationToken))
            return false;

        db.InsightReports.Add(new InsightReport
        {
            Id = Guid.NewGuid(),
            ReportId = report.ReportId,
            Resend = report.Resend,
            Kind = TextClip.Clip(report.Kind, 64),
            Title = TextClip.Clip(report.Title, 255),
            PeriodKey = TextClip.Clip(report.PeriodKey, 64),
            RecipientName = TextClip.Clip(report.RecipientName, 255),
            RecipientEmail = report.RecipientEmail,
            Summary = report.Summary,
            FileName = TextClip.Clip(report.FileName, 255),
            ContentType = TextClip.Clip(report.ContentType, 128),
            Content = report.Content,
            ReceivedAt = now
        });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // The same report arrived twice at the same moment.
            return false;
        }
    }

    public async Task<IReadOnlyList<InsightReportJob>> GetDueAsync(int take, DateTimeOffset now, CancellationToken cancellationToken) =>
        await db.InsightReports
            .Where(report => report.State == InsightReportState.Pending && (report.NextAttemptAt == null || report.NextAttemptAt <= now))
            .OrderBy(report => report.ReceivedAt)
            .Take(take)
            .Select(report => new InsightReportJob(
                report.Id,
                report.Kind,
                report.Title,
                report.RecipientName,
                report.RecipientEmail,
                report.Summary,
                report.Attempts))
            .ToListAsync(cancellationToken);

    public async Task CompleteAsync(
        Guid id,
        IReadOnlyList<OutboundDraft> messages,
        string? note,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            foreach (var message in messages)
            {
                db.OutboundMessages.Add(new OutboundMessage
                {
                    Id = Guid.NewGuid(),
                    ConversationId = message.ConversationId,
                    InsightReportId = message.InsightReportId,
                    Channel = message.Channel,
                    Recipient = message.Recipient,
                    ThreadKey = message.ThreadKey,
                    Subject = message.Subject,
                    Body = message.Body,
                    Reason = message.Reason,
                    State = OutboundState.Pending,
                    CreatedAt = now
                });
            }

            await db.SaveChangesAsync(cancellationToken);
            await db.InsightReports
                .Where(report => report.Id == id)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(report => report.State, InsightReportState.Queued)
                    .SetProperty(report => report.Note, note)
                    .SetProperty(report => report.NextAttemptAt, (DateTimeOffset?)null),
                    cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        });
    }

    public Task RetryAsync(Guid id, string error, DateTimeOffset retryAt, CancellationToken cancellationToken) =>
        db.InsightReports
            .Where(report => report.Id == id)
            .ExecuteUpdateAsync(update => update
                .SetProperty(report => report.Attempts, report => report.Attempts + 1)
                .SetProperty(report => report.Note, error)
                .SetProperty(report => report.NextAttemptAt, retryAt),
                cancellationToken);

    public Task<int> ClearContentAsync(DateTimeOffset receivedBefore, CancellationToken cancellationToken) =>
        db.InsightReports
            .Where(report => report.Content != null
                && report.State == InsightReportState.Queued
                && report.ReceivedAt < receivedBefore
                && !db.OutboundMessages.Any(message => message.InsightReportId == report.Id && message.State == OutboundState.Pending))
            .ExecuteUpdateAsync(update => update.SetProperty(report => report.Content, (byte[]?)null), cancellationToken);
}
