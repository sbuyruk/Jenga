using Jenga.DataAccess.Services.Common;
using Jenga.Models.IKYS;
using Jenga.Utility.Results;
using Microsoft.EntityFrameworkCore;

namespace Jenga.DataAccess.Services.IKYS;

public sealed partial class OvertimeService
{
    private const string ReassignedAction = "Onay birimi değişti";

    public Task<Result<AssignmentAdminData>> GetAssignmentsAsync(CancellationToken ct = default)
        => Run(false, async (db, actor) =>
        {
            Hr(actor);
            return await AlternativeUnits.ListAsync(db, AssignmentScope.Overtime, ct);
        }, ct);

    public Task<Result<int>> SaveAssignmentAsync(AssignmentInput input, CancellationToken ct = default)
        => ChangeAssignmentAsync(input.Id, input, ct);

    public Task<Result<int>> RemoveAssignmentAsync(int id, CancellationToken ct = default)
        => ChangeAssignmentAsync(id, null, ct);

    private Task<Result<int>> ChangeAssignmentAsync(int id, AssignmentInput? input, CancellationToken ct)
        => Run(true, async (db, actor) =>
        {
            Hr(actor);
            var change = await AlternativeUnits.ChangeAsync(db, AssignmentScope.Overtime, id, input, ct);
            if (change.IsFailure) throw new RuleException(change.Error);
            var (personId, previous, next, target) = change.Value;
            if (next != null && target != null)
            {
                // A unit without its own staff may have been absent when collection started.
                var periods = await ActivePeriods(db).Where(p => p.Status == OvertimePeriodStatus.Collecting &&
                    p.EndDate >= next.StartDate && (next.EndDate == null || p.StartDate <= next.EndDate) &&
                    !db.OvertimeDeliveries.Any(d => d.PeriodId == p.Id && d.UnitId == next.UnitId)).Select(p => p.Id).ToListAsync(ct);
                foreach (var period in periods)
                    db.OvertimeDeliveries.Add(new() { PeriodId = period, UnitId = target.Id, UnitName = target.Adi ?? "", ManagerId = target.AmirId });
            }
            await db.SaveChangesAsync(ct);

            // Only open entries covered by the old or new interval can change ownership.
            var open = db.OvertimeEntries.Where(e => e.PersonelId == personId && e.PeriodId == null &&
                (e.Status == OvertimeEntryStatus.Draft || e.Status == OvertimeEntryStatus.Pending || e.Status == OvertimeEntryStatus.Correction));
            var affected = new List<OvertimeEntry>();
            foreach (var range in new[] { previous, next }.OfType<AlternativeUnit>())
                affected.AddRange(await open.Where(e => e.WorkDate >= range.StartDate &&
                    (range.EndDate == null || e.WorkDate <= range.EndDate)).ToListAsync(ct));

            var changed = 0;
            foreach (var entry in affected.DistinctBy(e => e.Id))
            {
                var applies = next != null && entry.WorkDate >= next.StartDate && (next.EndDate == null || entry.WorkDate <= next.EndDate);
                var unit = applies ? target : null;
                if (entry.EffectiveUnitId == (unit?.Id ?? entry.UnitId)) continue;
                await EnsureOpen(db, entry.EffectiveUnitId, entry.WorkDate, ct);
                await EnsureOpen(db, unit?.Id ?? entry.UnitId, entry.WorkDate, ct);
                var oldName = entry.ApprovalUnitName ?? entry.UnitName;
                entry.ApprovalUnitId = unit?.Id;
                entry.ApprovalUnitName = unit?.Adi;
                var audit = Audit(db, ReassignedAction, $"{oldName} → {unit?.Adi ?? entry.UnitName}", entry.Id);
                if (entry.Status == OvertimeEntryStatus.Pending && entry.NotifyByEmail)
                {
                    var superseded = await db.OvertimeEvents.Where(e => e.EntryId == entry.Id &&
                        (e.Action == SentToManagerAction || e.Action == ReassignedAction || e.Action == "Amire gönderildi"))
                        .Select(e => e.Id).ToListAsync(ct);
                    foreach (var eventId in superseded)
                        await EmailQueue.CancelBatchAsync(db, EmailQueue.Entry, eventId, ct);
                    actor.EntriesToNotify.Add((entry, audit));
                }
                changed++;
            }
            return changed;
        }, ct);
}
