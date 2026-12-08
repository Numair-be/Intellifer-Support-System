using System.Net.Http.Headers;
using Intellifer.Hub.Application;
using Microsoft.Extensions.Options;

namespace Intellifer.Hub.Infrastructure;

/// <summary>Uploads an email's decrypted files to ENCRYPTED_MAIL_API_URL as one multipart/form-data request.</summary>
public sealed class EncryptedMailApiClient(IHttpClientFactory httpClients, IOptions<EncryptedMailOptions> options) : IEncryptedMailApi
{
    public const string HttpClientName = "encrypted-mail-api";

    public async Task<ApiAnswer> UploadAsync(string gmailMessageId, IReadOnlyList<UploadPart> parts, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        using var form = new MultipartFormDataContent();
        foreach (var part in parts)
        {
            var content = new ByteArrayContent(part.File.Content ?? []);
            content.Headers.ContentType = MediaTypeHeaderValue.TryParse(part.File.ContentType, out var type)
                ? type
                : new MediaTypeHeaderValue("application/octet-stream");
            form.Add(content, part.Field, part.File.FileName);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, settings.ApiUrl) { Content = form };
        // The same id on every retry of this email, so the API can ignore a repeat.
        request.Headers.TryAddWithoutValidation("X-Hub-Email-Id", gmailMessageId);
        if (!string.IsNullOrWhiteSpace(settings.ApiKey))
            request.Headers.TryAddWithoutValidation(settings.ApiKeyHeader, settings.ApiKey);

        // Verifying the files can take a while (ENCRYPTED_MAIL_API_TIMEOUT_MINUTES).
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(Math.Clamp(settings.TimeoutMinutes, 1, 120)));
        var client = httpClients.CreateClient(HttpClientName);
        client.Timeout = Timeout.InfiniteTimeSpan;
        using var response = await client.SendAsync(request, timeout.Token);
        return new ApiAnswer((int)response.StatusCode, await response.Content.ReadAsStringAsync(timeout.Token));
    }
}
