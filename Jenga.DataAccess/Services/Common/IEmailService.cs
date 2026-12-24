namespace Jenga.DataAccess.Services.Common;

/// <summary>
/// Enqueues standalone notifications. Success means persisted, not SMTP acceptance.
/// </summary>
public interface IEmailService
{
    /// <summary>Queues a plain-text/HTML e-mail.</summary>
    Task SendAsync(string to, string subject, string htmlBody, CancellationToken cancellationToken = default);

    /// <summary>Queues a separate copy for each distinct recipient.</summary>
    Task SendAsync(IEnumerable<string> recipients, string subject, string htmlBody, CancellationToken cancellationToken = default);

    async Task<bool> TrySendAsync(IEnumerable<string> recipients, string subject, string htmlBody, CancellationToken cancellationToken = default)
    {
        try { await SendAsync(recipients, subject, htmlBody, cancellationToken); return true; }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return false; }
    }
}
