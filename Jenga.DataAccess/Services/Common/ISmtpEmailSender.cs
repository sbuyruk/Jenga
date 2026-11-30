namespace Jenga.DataAccess.Services.Common;

public interface ISmtpEmailSender
{
    Task<bool> TrySendViaAsync(string smtpHost, IEnumerable<string> recipients, string subject, string htmlBody,
        CancellationToken cancellationToken = default);
}
