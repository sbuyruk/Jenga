using System.Net.Mail;
using Jenga.DataAccess.Data;
using Jenga.Models.Common;
using Microsoft.EntityFrameworkCore;

namespace Jenga.DataAccess.Services.Common;

public static class EmailQueue
{
    public const string Test = "Admin.Test";
    public const string Collection = "Overtime.Collection";
    public const string Cancellation = "Overtime.Cancellation";
    public const string Entry = "Overtime.Entry";

    // Keep valid recipients even if a different address in the same group is malformed.
    public static bool TryEnqueue(ApplicationDbContext db, string topic, IEnumerable<string> recipients,
        string subject, string htmlBody, int? batchId = null)
    {
        var addresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var valid = true;
        foreach (var recipient in recipients)
        {
            if (!MailAddress.TryCreate(recipient, out var address) || address.Address.Length > 320)
            {
                valid = false;
                continue;
            }
            if (addresses.Add(address.Address))
                Enqueue(db, topic, address.Address, subject, htmlBody, batchId);
        }
        return valid && addresses.Count > 0;
    }

    // The caller commits the message and its business changes in the same transaction.
    public static QueuedEmail Enqueue(ApplicationDbContext db, string topic, string recipient,
        string subject, string htmlBody, int? batchId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        ArgumentException.ThrowIfNullOrWhiteSpace(htmlBody);
        if (topic.Length > 80 || subject.Length > 500 || subject.Contains('\r') || subject.Contains('\n'))
            throw new ArgumentException("Geçersiz e-posta türü veya konusu.");
        if (!MailAddress.TryCreate(recipient, out var address) || address.Address.Length > 320)
            throw new ArgumentException("Geçersiz alıcı adresi.", nameof(recipient));

        var now = DateTime.UtcNow;
        return db.EmailQueue.Add(new QueuedEmail
        {
            UserLogin = db.MailUser, WebPart = topic, Topic = topic, BatchId = batchId, Recipient = address.Address, Subject = subject,
            HtmlBody = htmlBody, CreatedUtc = now, UpdatedUtc = now, AvailableUtc = now
        }).Entity;
    }

    // Never revoke a live lease. Its SMTP outcome still has to be recorded.
    public static Task<int> CancelBatchAsync(ApplicationDbContext db, string topic, int batchId, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        return db.EmailQueue.Where(x => x.Topic == topic && x.BatchId == batchId &&
                (x.Status == EmailStatus.Pending || x.Status == EmailStatus.Waiting || x.Status == EmailStatus.Processing || x.Status == EmailStatus.Failed))
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.StopRequested, true)
                .SetProperty(x => x.LastError, (string?)null)
                .SetProperty(x => x.UpdatedUtc, now)
                .SetProperty(x => x.HtmlBody, x => x.Status == EmailStatus.Processing ? x.HtmlBody : "")
                .SetProperty(x => x.Status, x => x.Status == EmailStatus.Processing ? x.Status : EmailStatus.Cancelled), ct);
    }
}
