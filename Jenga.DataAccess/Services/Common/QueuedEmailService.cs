using Jenga.DataAccess.Data;
using Jenga.Utility.Logging;
using Microsoft.EntityFrameworkCore;

namespace Jenga.DataAccess.Services.Common;

public sealed class QueuedEmailService(IDbContextFactory<ApplicationDbContext> factory, ILogService log) : IEmailService
{
    public Task SendAsync(string to, string subject, string htmlBody, CancellationToken cancellationToken = default)
        => SendAsync([to], subject, htmlBody, cancellationToken);

    public async Task SendAsync(IEnumerable<string> recipients, string subject, string htmlBody, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            if (!EmailQueue.TryEnqueue(db, "General", recipients, subject, htmlBody))
                throw new ArgumentException("Geçerli e-posta adresleri girin.", nameof(recipients));
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            log.LogException(ex, nameof(QueuedEmailService), "E-posta kuyruğa alınamadı.");
            throw;
        }
    }
}
