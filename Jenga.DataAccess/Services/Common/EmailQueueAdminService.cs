using Jenga.DataAccess.Data;
using Jenga.Models.Common;
using Jenga.Models.Enums;
using Jenga.Models.IKYS;
using Jenga.Utility.Logging;
using Jenga.Utility.Results;
using Microsoft.EntityFrameworkCore;

namespace Jenga.DataAccess.Services.Common;

public enum MailFilter { All, Waiting, Sent, Failed, Cancelled }

public sealed record MailRetry(int Id, DateTime UpdatedUtc);

public sealed record MailRow(int Id, string Topic, string Recipient, string Subject, EmailStatus Status,
    int Attempts, DateTime CreatedUtc, DateTime UpdatedUtc, DateTime AvailableUtc, bool CanRetry, string? LastError);

public sealed record MailList(List<MailRow> Rows, int Waiting, int Sent, int Failed, int Cancelled, int Page, bool CanManage)
{
    public const int PageSize = 25;
    public int Count(MailFilter filter) => filter switch
    {
        MailFilter.Waiting => Waiting, MailFilter.Sent => Sent, MailFilter.Failed => Failed,
        MailFilter.Cancelled => Cancelled, _ => Waiting + Sent + Failed + Cancelled
    };
    public int Pages(MailFilter filter) => Math.Max(1, (int)Math.Ceiling(Count(filter) / (double)PageSize));
}

public interface IEmailQueueAdminService
{
    Task<Result<MailList>> ListAsync(MailFilter filter, string? search, int page, CancellationToken ct = default);
    Task<Result> RetryAsync(IReadOnlyCollection<MailRetry> selection, CancellationToken ct = default);
}

public sealed class EmailQueueAdminService(IDbContextFactory<ApplicationDbContext> factory,
    IServiceAuthorizationContext authorization, ILogService log)
    : IEmailQueueAdminService
{
    private static IQueryable<QueuedEmail> Retryable(ApplicationDbContext db) =>
        db.EmailQueue.Where(x => x.Status == EmailStatus.Failed
            && !x.StopRequested && !string.IsNullOrWhiteSpace(x.HtmlBody)
            && !db.EmailDeliveries.Any(d => d.OutboxId == x.Id)
            && (x.Topic != EmailQueue.Collection || db.OvertimePeriods.Any(p => p.Id == x.BatchId && p.Status == OvertimePeriodStatus.Collecting))
            && (x.Topic != EmailQueue.Cancellation || db.OvertimePeriods.Any(p => p.Id == x.BatchId && p.Status == OvertimePeriodStatus.Cancelled)));

    public async Task<Result<MailList>> ListAsync(MailFilter filter, string? search, int page, CancellationToken ct = default)
    {
        try
        {
            if (!await authorization.HasPermissionAsync(ModuleName.Admin, Operation.View, ct))
                return Error.Forbidden("E-posta kuyruğunu görüntüleme yetkiniz yok.");
            if (!Enum.IsDefined(filter) || search?.Length > 200)
                return Error.Validation("Arama ve filtre değerlerini kontrol edin.");

            var manage = await authorization.HasPermissionAsync(ModuleName.Admin, Operation.Manage, ct);
            await using var db = await factory.CreateDbContextAsync(ct);
            var query = db.EmailQueue.AsNoTracking();
            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim();
                int.TryParse(term.TrimStart('#'), out var id);
                query = query.Where(x => x.Id == id || x.Recipient.Contains(term) || x.Subject.Contains(term));
            }

            var counts = await query.GroupBy(x => x.Status).Select(g => new { Status = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.Status, x => x.Count, ct);
            int Total(EmailStatus status) => counts.GetValueOrDefault(status);
            var result = new MailList([], Total(EmailStatus.Waiting) + Total(EmailStatus.Pending) + Total(EmailStatus.Processing), Total(EmailStatus.Sent),
                Total(EmailStatus.Failed), Total(EmailStatus.Cancelled), 1, manage);
            page = Math.Clamp(page, 1, result.Pages(filter));
            query = filter switch
            {
                MailFilter.Waiting => query.Where(x => x.Status == EmailStatus.Waiting || x.Status == EmailStatus.Pending || x.Status == EmailStatus.Processing),
                MailFilter.Sent => query.Where(x => x.Status == EmailStatus.Sent),
                MailFilter.Failed => query.Where(x => x.Status == EmailStatus.Failed),
                MailFilter.Cancelled => query.Where(x => x.Status == EmailStatus.Cancelled),
                _ => query
            };
            // Return metadata only. The stored message may contain private HR information.
            var retryable = Retryable(db);
            var rows = await query.OrderByDescending(x => x.UpdatedUtc).ThenByDescending(x => x.Id)
                .Skip((page - 1) * MailList.PageSize).Take(MailList.PageSize)
                .Select(x => new MailRow(x.Id, x.Topic, x.Recipient, x.Subject, x.Status, x.Attempts,
                    x.CreatedUtc, x.UpdatedUtc, x.AvailableUtc,
                    x.Status == EmailStatus.Failed && retryable.Any(m => m.Id == x.Id), x.LastError))
                .ToListAsync(ct);
            return result with { Rows = rows, Page = page };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            log.LogException(ex, nameof(EmailQueueAdminService));
            return Error.Unexpected("E-posta kuyruğu yüklenemedi. Lütfen yeniden deneyin.");
        }
    }

    public async Task<Result> RetryAsync(IReadOnlyCollection<MailRetry> selection, CancellationToken ct = default)
    {
        try
        {
            if (!await authorization.HasPermissionAsync(ModuleName.Admin, Operation.Manage, ct))
                return Result.Failure(Error.Forbidden("E-postaları yeniden gönderme yetkiniz yok."));
            var user = await authorization.GetUserNameAsync(ct);
            if (string.IsNullOrWhiteSpace(user)) return Result.Failure(Error.Forbidden("Oturum bilgisi bulunamadı."));
            if (selection.Count is < 1 or > MailList.PageSize || selection.DistinctBy(x => x.Id).Count() != selection.Count)
                return Result.Failure(Error.Validation("Geçerli bir e-posta seçin."));

            var selected = selection.OrderBy(x => x.Id).ToArray();
            var ids = selected.Select(x => x.Id).ToArray();
            await using var db = await factory.CreateDbContextAsync(ct);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var eligible = Retryable(db).Where(x => ids.Contains(x.Id));
            var rows = await eligible.Select(x => new { x.Id, x.UpdatedUtc })
                .OrderBy(x => x.Id).ToListAsync(ct);
            var conflict = Result.Failure(Error.Conflict("Seçim değişti veya artık gönderilemez. Hiçbir e-posta kuyruğa alınmadı. Listeyi yenileyin."));
            if (!rows.Select(x => new MailRetry(x.Id, x.UpdatedUtc)).SequenceEqual(selected)) return conflict;
            var now = DateTime.UtcNow;
            // Recheck each version in the UPDATE. A second click or a concurrent cancellation cannot enqueue a copy.
            foreach (var row in rows)
            {
                var changed = await eligible.Where(x => x.Id == row.Id && x.UpdatedUtc == row.UpdatedUtc)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, EmailStatus.Pending)
                        .SetProperty(x => x.Attempts, 0).SetProperty(x => x.LeaseId, (Guid?)null)
                        .SetProperty(x => x.LeaseUntilUtc, (DateTime?)null).SetProperty(x => x.SentUtc, (DateTime?)null)
                        .SetProperty(x => x.LastError, (string?)null)
                        .SetProperty(x => x.AvailableUtc, now).SetProperty(x => x.UpdatedUtc, now), ct);
                if (changed != 1) return conflict;
            }
            await tx.CommitAsync(ct);
            log.LogInfo($"E-postalar yeniden kuyruğa alındı. Kullanıcı {user.ReplaceLineEndings(" ")}, kuyruk kayıtları {string.Join(", ", ids)}.");
            return Result.Success();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            log.LogException(ex, nameof(EmailQueueAdminService));
            return Result.Failure(Error.Unexpected("E-postalar kuyruğa alınamadı. Listeyi yenileyip tekrar deneyin."));
        }
    }
}
