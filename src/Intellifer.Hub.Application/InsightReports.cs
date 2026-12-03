using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Intellifer.Hub.Application.Options;
using Intellifer.Hub.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Intellifer.Hub.Application;

/// <summary>A report from Intellifer Insights, as received.</summary>
public sealed record InsightReportDraft(
    Guid ReportId,
    int Resend,
    string Kind,
    string Title,
    string PeriodKey,
    string RecipientName,
    string RecipientEmail,
    string Summary,
    string FileName,
    string ContentType,
    byte[] Content);

/// <summary>A stored report whose messages are not queued yet. <see cref="Id"/> is the hub's own id.</summary>
public sealed record InsightReportJob(
    Guid Id,
    string Kind,
    string Title,
    string RecipientName,
    string RecipientEmail,
    string Summary,
    int Attempts);

public interface IInsightReportStore
{
    /// <summary>Stores the report. False when this (report id, resend) is already stored.</summary>
    Task<bool> AddAsync(InsightReportDraft report, DateTimeOffset now, CancellationToken cancellationToken);

    Task<IReadOnlyList<InsightReportJob>> GetDueAsync(int take, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Queues the messages and closes the report, in one transaction.</summary>
    Task CompleteAsync(Guid id, IReadOnlyList<OutboundDraft> messages, string? note, DateTimeOffset now, CancellationToken cancellationToken);

    Task RetryAsync(Guid id, string error, DateTimeOffset retryAt, CancellationToken cancellationToken);

    /// <summary>Deletes the PDFs of reports received before this time that have nothing left to send.</summary>
    Task<int> ClearContentAsync(DateTimeOffset receivedBefore, CancellationToken cancellationToken);
}

/// <summary>Employees by work email, for their WhatsApp number.</summary>
public interface IEmployeeDirectory
{
    bool IsConfigured { get; }

    Task<IReadOnlyList<TeamMember>> FindEmployeesAsync(string workEmail, CancellationToken cancellationToken);
}

/// <summary>Checks that Insights signed a request: HMAC-SHA256(secret, timestamp + "." + raw body), at most 5 minutes old.</summary>
public static class InsightSignature
{
    private const int MaxAgeSeconds = 300;
    private const string Prefix = "sha256=";

    public static bool IsValid(string secret, string? timestamp, string? signature, ReadOnlySpan<byte> rawBody, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(secret)
            || !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || Math.Abs(now.ToUnixTimeSeconds() - seconds) > MaxAgeSeconds
            || signature is null
            || !signature.StartsWith(Prefix, StringComparison.Ordinal))
            return false;

        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(secret));
        hmac.AppendData(Encoding.UTF8.GetBytes(timestamp + "."));
        hmac.AppendData(rawBody);
        var expected = Convert.ToHexStringLower(hmac.GetHashAndReset());
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expected),
            Encoding.UTF8.GetBytes(signature[Prefix.Length..]));
    }
}

/// <summary>
/// Forwards stored reports to their recipient only: an email with the PDF, and the same on WhatsApp when Odoo has a
/// work number for that email. The outbound queue does the sending and retrying.
/// </summary>
public sealed class InsightReportForwarder(
    IInsightReportStore store,
    IEmployeeDirectory employees,
    ISenderNormalizer normalizer,
    IOptions<PlaneOptions> options,
    IOptions<HubOptions> hubOptions,
    TimeProvider clock,
    ILogger<InsightReportForwarder> logger)
{
    /// <summary>After this many failed Odoo lookups the report goes out by email only.</summary>
    public const int MaxLookups = 5;

    private static readonly TimeSpan KeepContent = TimeSpan.FromDays(7);

    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        var queued = 0;
        foreach (var job in await store.GetDueAsync(10, clock.GetUtcNow(), cancellationToken))
        {
            if (!IsAllowed(job.RecipientEmail))
            {
                await store.CompleteAsync(job.Id, [], "Not sent: INSIGHTS_ONLY_TO does not include this email.", clock.GetUtcNow(), cancellationToken);
                continue;
            }

            string? chatId = null;
            string? note;
            try
            {
                (chatId, note) = await FindChatAsync(job.RecipientEmail, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                var attempts = job.Attempts + 1;
                note = TextClip.Clip($"Odoo lookup failed: {exception.Message}", 1_000);
                logger.LogWarning("Report {Id}, attempt {Attempts}: {Error}", job.Id, attempts, note);
                if (attempts < MaxLookups)
                {
                    var delay = TimeSpan.FromSeconds(30 * Math.Pow(2, attempts - 1));
                    await store.RetryAsync(job.Id, note, clock.GetUtcNow() + delay, cancellationToken);
                    continue;
                }
            }

            var messages = Compose(job, chatId).ToList();
            await store.CompleteAsync(job.Id, messages, note, clock.GetUtcNow(), cancellationToken);
            queued += messages.Count;
            logger.LogInformation("Queued {Kind} report {Id}: {Count} message(s)", job.Kind, job.Id, messages.Count);
        }

        await store.ClearContentAsync(clock.GetUtcNow() - KeepContent, cancellationToken);
        return queued;
    }

    private bool IsAllowed(string email) =>
        string.IsNullOrWhiteSpace(hubOptions.Value.InsightsOnlyTo)
        || hubOptions.Value.InsightsOnlyTo
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Contains(email, StringComparer.OrdinalIgnoreCase);

    private async Task<(string? ChatId, string? Note)> FindChatAsync(string email, CancellationToken cancellationToken)
    {
        if (!employees.IsConfigured)
            return (null, "Email only: Odoo is not configured.");

        // Reports are confidential: only an exact email match counts, and only when it leads to a single number.
        var chats = (await employees.FindEmployeesAsync(email, cancellationToken))
            .Where(employee => string.Equals(employee.Email?.Trim(), email, StringComparison.OrdinalIgnoreCase))
            .Select(employee => WhatsAppChat.FromPhone(normalizer, employee.Phone))
            .OfType<string>()
            .Distinct()
            .ToList();
        return chats.Count switch
        {
            1 => (chats[0], null),
            0 => (null, "Email only: no work phone in Odoo for this email."),
            _ => (null, "Email only: several employees in Odoo share this email.")
        };
    }

    private IEnumerable<OutboundDraft> Compose(InsightReportJob job, string? chatId)
    {
        var signature = string.IsNullOrWhiteSpace(options.Value.ReplySignature) ? "Support" : options.Value.ReplySignature.Trim();
        var reason = $"report:{job.Kind}";
        // The first line of the summary names the report, the person and the period.
        var headline = job.Summary.Split('\n')[0].Trim();
        yield return new OutboundDraft(
            null,
            ChannelType.Email,
            job.RecipientEmail,
            "",
            TextClip.Clip(headline.Length == 0 ? job.Title : headline, 200),
            $"Hello {job.RecipientName},\n\n{job.Summary}\n\nThe full report is attached.\n\nRegards,\n{signature}",
            reason,
            job.Id);

        if (chatId is not null)
            yield return new OutboundDraft(null, ChannelType.WhatsApp, chatId, chatId, null, job.Summary, reason, job.Id);
    }
}
