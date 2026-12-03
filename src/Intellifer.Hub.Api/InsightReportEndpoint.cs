using System.Net.Mail;
using System.Text.Json;
using Intellifer.Hub.Application;
using Intellifer.Hub.Application.Options;
using Microsoft.Extensions.Options;

namespace Intellifer.Hub.Api;

/// <summary>
/// POST /insights/reports: a signed report from Intellifer Insights. Answers 200 once it is stored, 409 when this
/// (id, resend) is already stored; the worker forwards it to the recipient. Insights retries on any other answer.
/// </summary>
public static class InsightReportEndpoint
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<IResult> ReceiveAsync(
        HttpRequest request,
        IInsightReportStore store,
        IOptions<HubOptions> options,
        TimeProvider clock,
        ILogger<InsightReportForwarder> logger,
        CancellationToken cancellationToken)
    {
        var secret = options.Value.InsightsSecret;
        if (string.IsNullOrWhiteSpace(secret))
            return Results.Json(new { error = "INSIGHTS_SECRET is not set on the hub." }, statusCode: StatusCodes.Status503ServiceUnavailable);

        // The signature covers the exact bytes received, so read them before parsing.
        using var buffer = new MemoryStream();
        await request.Body.CopyToAsync(buffer, cancellationToken);
        var rawBody = buffer.GetBuffer().AsMemory(0, (int)buffer.Length);
        if (!InsightSignature.IsValid(
                secret,
                request.Headers["X-Insights-Timestamp"],
                request.Headers["X-Insights-Signature"],
                rawBody.Span,
                clock.GetUtcNow()))
            return Results.Json(new { error = "The signature or timestamp is not valid." }, statusCode: StatusCodes.Status401Unauthorized);

        Payload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<Payload>(rawBody.Span, Json);
        }
        catch (JsonException exception)
        {
            return Invalid($"The body is not a valid report: {exception.Message}");
        }

        if (payload is not { Id: { } id, Event: "report.ready", Report: { } report, Recipient: { } recipient, Attachment: { } attachment })
            return Invalid("Expected event report.ready with id, report, recipient and attachment.");
        if (!MailAddress.TryCreate(recipient.Email?.Trim(), out var address) || address.Address.Length > 320)
            return Invalid("recipient.email is not an email address.");
        if (attachment.Base64 is not { Length: > 0 } content)
            return Invalid("attachment.base64 is empty.");

        var title = Or(report.Title, "Report");
        var stored = await store.AddAsync(
            new InsightReportDraft(
                id,
                payload.Resend,
                Or(report.Kind, "report"),
                title,
                report.PeriodKey ?? "",
                Or(recipient.Name, address.Address),
                address.Address,
                Or(payload.Summary, title),
                Or(attachment.FileName, "report.pdf"),
                Or(attachment.ContentType, "application/pdf"),
                content),
            clock.GetUtcNow(),
            cancellationToken);

        logger.LogInformation("{Kind} report {ReportId} (resend {Resend}) {Result}", report.Kind, id, payload.Resend, stored ? "stored" : "is a duplicate");
        return stored
            ? Results.Ok(new { status = "stored" })
            : Results.Json(new { status = "duplicate" }, statusCode: StatusCodes.Status409Conflict);

        IResult Invalid(string error)
        {
            logger.LogWarning("Rejected a signed Insights report: {Error}", error);
            return Results.BadRequest(new { error });
        }
    }

    private static string Or(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    // Only the fields the hub uses. The JSON reader decodes the base64.
    private sealed record Payload(Guid? Id, int Resend, string? Event, ReportInfo? Report, RecipientInfo? Recipient, string? Summary, AttachmentInfo? Attachment);

    private sealed record ReportInfo(string? Kind, string? Title, string? PeriodKey);

    private sealed record RecipientInfo(string? Name, string? Email);

    private sealed record AttachmentInfo(string? FileName, string? ContentType, byte[]? Base64);
}
