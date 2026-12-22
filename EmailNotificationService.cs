using Microsoft.Extensions.Configuration;

namespace SqlAgentManager;

internal sealed class EmailNotificationService
{
    private readonly HttpClient _httpClient;
    private readonly IConfiguration _settings;

    public EmailNotificationService(HttpClient httpClient, IConfiguration settings)
    {
        _httpClient = httpClient;
        _settings = settings;
    }

    public async Task SendAsync(string[] recipients, string subject, string? htmlBody, string? textBody = null)
    {
        var emailClient = new EmailServiceClient(_httpClient, _settings);
        try
        {
            var message = new EmailMessageRequest(To: recipients, Subject: subject, Html: htmlBody, Text: textBody);
            string responseJson = await emailClient.SendMailAsync(message);
            Console.WriteLine(responseJson);
        }
        catch (EmailServiceException ex)
        {
            Console.Error.WriteLine($"[{ex.Code}] {ex.Message}");
        }
    }
}
