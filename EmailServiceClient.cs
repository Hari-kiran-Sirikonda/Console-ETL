using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace SqlAgentManager;

public sealed record EmailAttachmentInput(
    string FileName,
    byte[] Content,
    string ContentType,
    bool IsInline = false,
    string? ContentId = null);

public sealed record EmailMessageRequest(
    IEnumerable<string>? To = null,
    IEnumerable<string>? Cc = null,
    IEnumerable<string>? Bcc = null,
    string? From = null,
    string? ReplyTo = null,
    string? Subject = null,
    string? Html = null,
    string? Text = null,
    IEnumerable<EmailAttachmentInput>? Attachments = null);

public sealed record ConvertedAttachment(
    [property: JsonPropertyName("fileName")] string FileName,
    [property: JsonPropertyName("contentBase64")] string ContentBase64,
    [property: JsonPropertyName("contentType")] string ContentType,
    [property: JsonPropertyName("contentId")] string? ContentId = null);

public sealed record EmailApiPayload(
    [property: JsonPropertyName("to")] IReadOnlyList<string> To,
    [property: JsonPropertyName("cc")] IReadOnlyList<string>? Cc,
    [property: JsonPropertyName("bcc")] IReadOnlyList<string>? Bcc,
    [property: JsonPropertyName("from")] string? From,
    [property: JsonPropertyName("fromName")] string? FromName,
    [property: JsonPropertyName("replyTo")] string? ReplyTo,
    [property: JsonPropertyName("subject")] string Subject,
    [property: JsonPropertyName("htmlBody")] string? HtmlBody,
    [property: JsonPropertyName("textBody")] string? TextBody,
    [property: JsonPropertyName("embeddedImages")] IReadOnlyList<ConvertedAttachment>? EmbeddedImages,
    [property: JsonPropertyName("attachments")] IReadOnlyList<ConvertedAttachment>? Attachments);

public sealed class EmailServiceException : Exception
{
    public string Code { get; }

    public EmailServiceException(string message, Exception? innerException = null, string code = "EEMAILSERVICE")
        : base(message, innerException)
    {
        Code = code;
    }
}

public sealed class EmailServiceClient
{
    private const int DefaultTimeoutMs = 120_000;
    private const int MaxSubjectLength = 255;

    private static readonly Regex EmailPattern =
        new(@"^[^\s@]+@[^\s@]+\.[^\s@]+$", RegexOptions.Compiled);

    private static readonly JsonSerializerOptions PayloadSerializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly IConfiguration _settings;

    public EmailServiceClient(HttpClient httpClient, IConfiguration settings)
    {
        _httpClient = httpClient;
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    private static string GetRequiredSetting(IConfiguration settings, string key)
    {
        string? value = settings[key];
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"Setting '{key}' is missing in appsettings.json.");

        return value;
    }

    public async Task<string> SendMailAsync(EmailMessageRequest? mail = null, CancellationToken cancellationToken = default)
    {
        mail ??= new EmailMessageRequest();

        string baseUrl = GetRequiredSetting(_settings, "EMAIL_SERVICE_URL");
        string apiKey = GetRequiredSetting(_settings, "EMAIL_SERVICE_API_KEY");

        List<string> to = ToAddressList(mail.To);
        List<string> cc = ToAddressList(mail.Cc);
        List<string> bcc = ToAddressList(mail.Bcc);

        if (to.Count == 0)
        {
            throw new InvalidOperationException("No recipients defined");
        }

        string? rawFrom = !string.IsNullOrWhiteSpace(mail.From)
            ? mail.From
            : _settings["EMAIL_USER"];

        (string? SenderAddress, string? SenderName) sender = ParseAddress(rawFrom);
        string? replyTo = ToAddressList(mail.ReplyTo is not null ? [mail.ReplyTo] : null).FirstOrDefault();

        (List<ConvertedAttachment> files, List<ConvertedAttachment> inline) =
            await ConvertAttachmentsAsync(mail.Attachments, cancellationToken);

        string normalizedSubject = Regex.Replace(mail.Subject ?? string.Empty, @"\s+", " ").Trim();
        string subject = normalizedSubject.Length > MaxSubjectLength
            ? normalizedSubject[..MaxSubjectLength]
            : normalizedSubject;

        bool hasValidSender = !string.IsNullOrEmpty(sender.SenderAddress) && EmailPattern.IsMatch(sender.SenderAddress);

        var payload = new EmailApiPayload(
            To: to,
            Cc: cc.Count > 0 ? cc : null,
            Bcc: bcc.Count > 0 ? bcc : null,
            From: hasValidSender ? sender.SenderAddress : null,
            FromName: hasValidSender && !string.IsNullOrWhiteSpace(sender.SenderName) ? sender.SenderName : null,
            ReplyTo: string.IsNullOrWhiteSpace(replyTo) ? null : replyTo,
            Subject: subject,
            HtmlBody: string.IsNullOrEmpty(mail.Html) ? null : mail.Html,
            TextBody: string.IsNullOrEmpty(mail.Text) ? null : mail.Text,
            EmbeddedImages: inline.Count > 0 ? inline : null,
            Attachments: files.Count > 0 ? files : null);

        string? timeoutRaw = _settings["EMAIL_SERVICE_TIMEOUT_MS"];
        int timeoutMs = int.TryParse(timeoutRaw, out int parsedTimeout) && parsedTimeout > 0
            ? parsedTimeout
            : DefaultTimeoutMs;

        string normalizedBaseUrl = baseUrl.EndsWith('/') ? baseUrl : $"{baseUrl}/";
        Uri endpoint = new(new Uri(normalizedBaseUrl, UriKind.Absolute), "api/email/send");

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Add("X-Api-Key", apiKey);
        request.Content = JsonContent.Create(payload, options: PayloadSerializerOptions);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, timeoutCts.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new EmailServiceException(
                $"EmailService request failed: no response within {timeoutMs} ms",
                ex);
        }
        catch (HttpRequestException ex)
        {
            string reason = ex.InnerException?.Message ?? ex.Message;
            throw new EmailServiceException(
                $"EmailService request failed: {reason}",
                ex);
        }

        using (response)
        {
            string responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new EmailServiceException(
                    $"EmailService request failed: HTTP {(int)response.StatusCode} ({response.ReasonPhrase}) - {responseBody}");
            }

            return responseBody;
        }
    }

    private static List<string> ToAddressList(IEnumerable<string>? addresses)
    {
        if (addresses is null)
        {
            return [];
        }

        return addresses
            .Select(a => a?.Trim())
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Cast<string>()
            .ToList();
    }

    private static (string? Address, string? Name) ParseAddress(string? rawAddress)
    {
        if (string.IsNullOrWhiteSpace(rawAddress))
        {
            return (null, null);
        }

        string trimmed = rawAddress.Trim();
        int angleStart = trimmed.IndexOf('<');
        int angleEnd = trimmed.IndexOf('>');

        if (angleStart >= 0 && angleEnd > angleStart)
        {
            string displayName = trimmed[..angleStart].Trim().Trim('"');
            string email = trimmed[(angleStart + 1)..angleEnd].Trim();
            return (email, string.IsNullOrWhiteSpace(displayName) ? null : displayName);
        }

        return (trimmed, null);
    }

    private static Task<(List<ConvertedAttachment> Files, List<ConvertedAttachment> Inline)> ConvertAttachmentsAsync(
        IEnumerable<EmailAttachmentInput>? attachments,
        CancellationToken cancellationToken)
    {
        var files = new List<ConvertedAttachment>();
        var inline = new List<ConvertedAttachment>();

        if (attachments is null)
        {
            return Task.FromResult((files, inline));
        }

        foreach (EmailAttachmentInput attachment in attachments)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var converted = new ConvertedAttachment(
                FileName: attachment.FileName,
                ContentBase64: Convert.ToBase64String(attachment.Content),
                ContentType: attachment.ContentType,
                ContentId: attachment.IsInline ? attachment.ContentId : null);

            if (attachment.IsInline)
            {
                inline.Add(converted);
            }
            else
            {
                files.Add(converted);
            }
        }

        return Task.FromResult((files, inline));
    }
}