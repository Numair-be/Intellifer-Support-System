namespace Intellifer.Hub.Domain.Entities;

public enum InsightReportState
{
    /// <summary>Stored; its email and WhatsApp message are not queued yet.</summary>
    Pending = 1,

    /// <summary>The messages are in outbound_messages, which sends and retries them.</summary>
    Queued = 2
}

/// <summary>A report from Intellifer Insights (end of day, week, month or year), to forward to one person.</summary>
public sealed class InsightReport
{
    public Guid Id { get; set; }

    /// <summary>Insights' id. Together with <see cref="Resend"/> it identifies a delivery; a repeat is a duplicate.</summary>
    public Guid ReportId { get; set; }

    public int Resend { get; set; }

    /// <summary>E.g. "employee-day" or "lead-week".</summary>
    public string Kind { get; set; } = "";

    public string Title { get; set; } = "";

    public string PeriodKey { get; set; } = "";

    public string RecipientName { get; set; } = "";

    public string RecipientEmail { get; set; } = "";

    public string Summary { get; set; } = "";

    public string FileName { get; set; } = "";

    public string ContentType { get; set; } = "";

    /// <summary>The PDF. Cleared some days after it was sent; Insights keeps the original.</summary>
    public byte[]? Content { get; set; }

    public InsightReportState State { get; set; } = InsightReportState.Pending;

    public int Attempts { get; set; }

    public DateTimeOffset? NextAttemptAt { get; set; }

    /// <summary>Why there was no WhatsApp message, or the last lookup error.</summary>
    public string? Note { get; set; }

    public DateTimeOffset ReceivedAt { get; set; }
}
