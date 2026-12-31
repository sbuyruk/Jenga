using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;
using Jenga.Models.Sistem;
using Jenga.Models.Enums;

namespace Jenga.Models.IKYS;

public enum OvertimeEntryStatus { Draft, Pending, Approved, Rejected, Correction }
public enum OvertimePeriodStatus { Collecting, AwaitingSignature, Finalized, Cancelled }
public enum OvertimeDeliveryStatus { Requested, Issued, Received }

[Table("OvertimeEntry_Table")]
public sealed class OvertimeEntry : BaseModel
{
    public PersonelTipi? PersonnelType { get; set; }
    [MaxLength(200)] public string? KadroHariciKurum { get; set; }
    public int PersonelId { get; set; }
    public int UnitId { get; set; }
    public int? ApprovalUnitId { get; set; }
    [MaxLength(200)] public string? ApprovalUnitName { get; set; }
    [NotMapped] public int EffectiveUnitId => ApprovalUnitId ?? UnitId;
    [NotMapped] public bool AwaitingMyReview { get; set; }
    [Column(TypeName = "date")] public DateTime WorkDate { get; set; }
    [MaxLength(200)] public string FullName { get; set; } = "";
    public int SicilNo { get; set; }
    [MaxLength(200)] public string UnitName { get; set; } = "";
    [MaxLength(200)] public string Title { get; set; } = "";
    public int NormalWeeklyMinutes { get; set; }
    [Required, MaxLength(2000)] public string Reason { get; set; } = "";
    public OvertimeEntryStatus Status { get; set; }
    public bool NotifyByEmail { get; set; } = true;
    [MaxLength(2000)] public string? ReviewReason { get; set; }
    public int? PeriodId { get; set; }
    public List<OvertimeInterval> Intervals { get; set; } = [];
    [Timestamp] public byte[] Version { get; set; } = [];
}

[Table("OvertimeInterval_Table")]
public sealed class OvertimeInterval
{
    public int Id { get; set; }
    public int EntryId { get; set; }
    public int StartMinute { get; set; }
    public int EndMinute { get; set; }
}

[Table("OvertimePeriod_Table")]
public sealed class OvertimePeriod : BaseModel
{
    [NotMapped] public List<OvertimePersonOption> DelegatedReportPeople { get; set; } = [];
    [NotMapped] public int RecipientCount { get; set; }
    [NotMapped] public int AcceptedCount { get; set; }
    [NotMapped] public int QueuedCount { get; set; }
    [Required, MaxLength(200)] public string Name { get; set; } = "";
    [Column(TypeName = "date")] public DateTime StartDate { get; set; }
    [Column(TypeName = "date")] public DateTime EndDate { get; set; }
    [Column(TypeName = "date")] public DateTime DueDate { get; set; }
    public OvertimePeriodStatus Status { get; set; }
    public int SignatureRevision { get; set; }
    public DateTime? FinalizedAt { get; set; }
    [MaxLength(200)] public string? SignedFileName { get; set; }
    [MaxLength(100)] public string? SignedContentType { get; set; }
    public byte[]? SignedDocument { get; set; }
    [Timestamp] public byte[] Version { get; set; } = [];
}

public sealed record OvertimeCollectionPreview(string Name, DateTime Start, DateTime End, DateTime DueDate,
    int RecipientCount, int MissingCount, int DuplicateCount, string RecipientFingerprint, bool SendEmail = true);

public sealed record CancelledOvertimeCall(int Id, string Name, DateTime Start, DateTime End,
    string Reason, string? CancelledBy, DateTime? CancelledAt, int NotificationCount, int AcceptedCount,
    int QueuedCount = 0, bool WaitingForReceipt = false);

[Table("OvertimeDelivery_Table")]
public sealed class OvertimeDelivery : BaseModel
{
    [NotMapped] public int EntryCount => DraftEntryCount + PendingEntryCount + CorrectionEntryCount + RejectedEntryCount + ApprovedEntryCount;
    [NotMapped] public int DraftEntryCount { get; set; }
    [NotMapped] public int PendingEntryCount { get; set; }
    [NotMapped] public int CorrectionEntryCount { get; set; }
    [NotMapped] public int RejectedEntryCount { get; set; }
    [NotMapped] public int ApprovedEntryCount { get; set; }
    public int PeriodId { get; set; }
    public int UnitId { get; set; }
    public int? ManagerId { get; set; }
    public string? SignaturesJson { get; set; }
    [MaxLength(200)] public string UnitName { get; set; } = "";
    public OvertimeDeliveryStatus Status { get; set; }
    public int Revision { get; set; }
    public DateTime? IssuedAt { get; set; }
    public DateTime? ReceivedAt { get; set; }
    [Timestamp] public byte[] Version { get; set; } = [];
}

[Table("OvertimeSchedule_Table")]
public sealed class OvertimeSchedule : BaseModel
{
    public int TitleId { get; set; }
    public int WeeklyHours { get; set; }
}

[Table("OvertimeResult_Table")]
public sealed class OvertimePersonResult : BaseModel
{
    public PersonelTipi? PersonnelType { get; set; }
    [MaxLength(200)] public string? KadroHariciKurum { get; set; }
    public int PeriodId { get; set; }
    public int PersonelId { get; set; }
    [MaxLength(200)] public string FullName { get; set; } = "";
    public int SicilNo { get; set; }
    public int RawMinutes { get; set; }
    public int RoundedMinutes { get; set; }
    [MaxLength(50)] public string RuleVersion { get; set; } = "2026-11-v1";
    public string WeeksJson { get; set; } = "[]";
}

[Table("OvertimeEvent_Table")]
public sealed class OvertimeEvent : BaseModel
{
    public int? EntryId { get; set; }
    public int? PeriodId { get; set; }
    [MaxLength(80)] public string Action { get; set; } = "";
    public string Details { get; set; } = "";
}

[Table("OvertimeDelegation_Table")]
public sealed class OvertimeDelegation : BaseModel
{
    public int DelegatePersonelId { get; set; }
    public int TargetPersonelId { get; set; }
    public bool IsActive { get; set; }
    public bool IsSigner { get; set; }
}

public sealed record OvertimePersonOption(int Id, string FullName, string UserName, int SicilNo);
public sealed record OvertimeDelegationLink(int DelegatePersonelId, int TargetPersonelId, bool IsSigner);
public sealed class OvertimeDelegationAdminData
{
    public List<OvertimePersonOption> People { get; set; } = [];
    public List<OvertimeDelegationLink> Assignments { get; set; } = [];
}

public sealed class OvertimeEntryInput
{
    public List<int> PersonelIds { get; set; } = [];
    public int Id { get; set; }
    public int? PersonelId { get; set; }
    public byte[] Version { get; set; } = [];
    public DateTime WorkDate { get; set; } = DateTime.Today;
    public DateTime? EndWorkDate { get; set; }
    public string Reason { get; set; } = "";
    public bool Submit { get; set; }
    public bool NotifyByEmail { get; set; } = true;
    public List<OvertimeTimeInput> Intervals { get; set; } = [new()];

    // Bitiş tarihi yalnızca ilk aralığa aittir. Ek aralıklar da çalışma gününde başlar.
    public int GetEndMinute(OvertimeTimeInput interval)
    {
        var nextDay = interval.EndsNextDay || (interval == Intervals[0] && EndWorkDate?.Date > WorkDate.Date);
        return interval.End.Hour * 60 + interval.End.Minute + (nextDay ? 1440 : 0);
    }

    public DateTime LastWorkDate => Intervals.Any(x => GetEndMinute(x) > 1440) ? WorkDate.Date.AddDays(1) : WorkDate.Date;

    public string? IntervalError()
    {
        if (Intervals.Count is < 1 or > 12) return "Bir gün için 1–12 çalışma aralığı girin.";
        if (EndWorkDate is DateTime end && (end.Date - WorkDate.Date).Days is < 0 or > 1)
            return "Bitiş tarihi çalışma günü veya ertesi gün olmalıdır.";

        var previousEnd = 0;
        foreach (var interval in Intervals.OrderBy(x => x.StartMinute))
        {
            var endMinute = GetEndMinute(interval);
            if (endMinute - interval.StartMinute is <= 0 or > 1440)
                return "Bitiş başlangıçtan sonra olmalı ve tek çalışma aralığı 24 saati aşmamalıdır.";
            if (interval.StartMinute < previousEnd) return "Çalışma aralıkları çakışamaz.";
            if (endMinute > 1440 && WorkDate.Date == DateTime.MaxValue.Date)
                return "Çalışmanın bittiği tarih geçersiz.";
            previousEnd = endMinute;
        }
        return null;
    }
}

public sealed class OvertimeTimeInput
{
    public TimeOnly Start { get; set; } = new(17, 0);
    public TimeOnly End { get; set; } = new(19, 0);
    public bool EndsNextDay => End < Start;
    public int StartMinute => Start.Hour * 60 + Start.Minute;
}

public sealed record OvertimeWeek(DateTime Monday, int NormalMinutes, int GrossMinutes, int RestMinutes, int OvertimeMinutes);
public sealed record OvertimeTitleOption(int Id, string Name, int? WeeklyHours);
public sealed class OvertimeWorkspace
{
    public List<OvertimeExternalInstitution> ExternalInstitutions { get; set; } = [];
    public int PersonelId { get; set; }
    public string FullName { get; set; } = "";
    public bool IsHr { get; set; }
    public bool IsManager { get; set; }
    public List<OvertimeEntry> Entries { get; set; } = [];
    public List<OvertimePeriod> Periods { get; set; } = [];
    public List<CancelledOvertimeCall> CancelledCalls { get; set; } = [];
    public List<OvertimeDelivery> Deliveries { get; set; } = [];
    public List<OvertimeTitleOption> Titles { get; set; } = [];
    public List<OvertimePersonOption> DelegatedPeople { get; set; } = [];
}

public sealed record OvertimeExternalInstitution(int PersonelId, string FullName, string? Institution);

public sealed class OvertimeReport
{
    public string? PersonelName { get; set; }
    public Dictionary<OvertimeEntryStatus, int> EntryStatusCounts { get; set; } = [];
    public HashSet<DateTime> PublicHolidays { get; set; } = [];
    public Dictionary<DateTime, int> PublicHolidayStartMinutes { get; set; } = [];
    public OvertimePeriod Period { get; set; } = new();
    public List<OvertimeEntry> Entries { get; set; } = [];
    public List<OvertimePersonResult> Results { get; set; } = [];
    public List<OvertimeEvent> Events { get; set; } = [];
    public bool CanSeeSummary { get; set; }
    public bool IsPreview { get; set; }
    public string Reference { get; set; } = "";
    public Dictionary<int, OvertimeUnitSignatures> UnitSignatures { get; set; } = [];
    public Dictionary<int, OvertimeSigner> EntrySigners { get; set; } = [];
    public int? DelegatePersonelId { get; set; }
    public string? DelegateName { get; set; }
    public string? DelegateDuty { get; set; }
    public string PersonnelDirectorName { get; set; } = "Personel ve İdari İşler Direktörü tanımlanmamış";
    public string? SummaryDeputyGeneralManagerName { get; set; }

    public IEnumerable<OvertimeSigner> MonthlySignatures(OvertimeEntry entry)
    {
        var unit = UnitSignatures.GetValueOrDefault(entry.EffectiveUnitId) ?? new OvertimeUnitSignatures();
        var manager = entry.ApprovalUnitId.HasValue && (string.IsNullOrWhiteSpace(unit.ManagerName) || unit.ManagerName == OvertimeUnitSignatures.MissingManager)
            ? null : new OvertimeSigner(unit.ManagerId, unit.ManagerName, unit.ManagerDuty);
        var deputy = entry.ApprovalUnitId.HasValue
            ? unit.HomeUnitDeputies.GetValueOrDefault(entry.UnitId)
            : unit.Deputy();
        var authorized = entry.ApprovalUnitId.HasValue
            ? EntrySigners.GetValueOrDefault(entry.PersonelId)
            : string.IsNullOrWhiteSpace(DelegateName) ? null : new OvertimeSigner(DelegatePersonelId, DelegateName, DelegateDuty ?? "");

        if (authorized is not null && !authorized.Matches(manager) && !authorized.Matches(deputy))
            yield return authorized;
        if (manager is not null) yield return manager;
        if (deputy is not null && !deputy.Matches(manager))
            yield return deputy;
    }
}

public sealed record OvertimeSigner(int? PersonelId, string Name, string Duty)
{
    // Eski imza kayıtlarında personel numarası bulunmayabilir.
    public bool Matches(OvertimeSigner? other) => other is not null &&
        (PersonelId.HasValue && other.PersonelId.HasValue
            ? PersonelId == other.PersonelId
            : string.Equals(Name.Trim(), other.Name.Trim(), StringComparison.OrdinalIgnoreCase)
                && string.Equals(Duty.Trim(), other.Duty.Trim(), StringComparison.OrdinalIgnoreCase));
}

public sealed class OvertimeUnitSignatures
{
    public const string MissingManager = "Birim yöneticisi tanımlanmamış";
    public int? ManagerId { get; set; }
    public int? DeputyGeneralManagerId { get; set; }
    public string ManagerName { get; set; } = MissingManager;
    public string ManagerDuty { get; set; } = "Birim Yöneticisi";
    public string? DeputyGeneralManagerName { get; set; }
    public Dictionary<int, OvertimeSigner?> HomeUnitDeputies { get; set; } = [];

    public OvertimeSigner? Deputy() => string.IsNullOrWhiteSpace(DeputyGeneralManagerName) ? null
        : new(DeputyGeneralManagerId, DeputyGeneralManagerName, "Genel Müdür Yardımcısı");
}

public static class OvertimeDisplay
{
    public static string EventDetails(string details)
    {
        if (!details.StartsWith('{')) return details;
        try
        {
            using var json = JsonDocument.Parse(details);
            if (json.RootElement.TryGetProperty("After", out var after))
            {
                var text = "Kaydedilen bilgiler:\n" + SnapshotText(after);
                if (json.RootElement.TryGetProperty("Before", out var before) && before.ValueKind == JsonValueKind.Object)
                    text = "Önceki bilgiler:\n" + SnapshotText(before) + "\n\n" + text;
                return text;
            }
            if (json.RootElement.TryGetProperty("FullName", out var person) && json.RootElement.TryGetProperty("Intervals", out _))
                return $"Personel: {person.GetString()}\n{SnapshotText(json.RootElement)}";
            if (json.RootElement.TryGetProperty("Reason", out var reason))
                return reason.GetString() ?? "";
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { }
        return details;
    }

    private static string SnapshotText(JsonElement snapshot)
    {
        var intervals = snapshot.GetProperty("Intervals").EnumerateArray()
            .Select(x => $"{Duration(x.GetProperty("StartMinute").GetInt32())}–{Duration(x.GetProperty("EndMinute").GetInt32())}");
        var approvalUnit = snapshot.TryGetProperty("ApprovalUnitName", out var name) && name.ValueKind == JsonValueKind.String
            ? $"\nOnay birimi: {name.GetString()}" : "";
        return $"Tarih: {snapshot.GetProperty("WorkDate").GetDateTime():dd.MM.yyyy}\nÇalışma aralıkları: {string.Join(" / ", intervals)}\nÇalışma sebebi: {snapshot.GetProperty("Reason").GetString()}\nBirim: {snapshot.GetProperty("UnitName").GetString()}{approvalUnit}\nUnvan: {snapshot.GetProperty("Title").GetString()}\nHaftalık çalışma: {Duration(snapshot.GetProperty("NormalWeeklyMinutes").GetInt32())}";
    }

    public static string Duration(int minutes) => $"{minutes / 60}:{minutes % 60:00}";
    public static string Label(this OvertimeEntryStatus status) => status switch
    {
        OvertimeEntryStatus.Draft => "Taslak", OvertimeEntryStatus.Pending => "Yönetici onayında",
        OvertimeEntryStatus.Approved => "Onaylandı", OvertimeEntryStatus.Rejected => "Reddedildi",
        _ => "Düzeltme bekliyor"
    };
    public static string Label(this OvertimePeriodStatus status) => status switch
    {
        OvertimePeriodStatus.Collecting => "Birimlerden toplanıyor",
        OvertimePeriodStatus.AwaitingSignature => "GMY ıslak imzasında",
        OvertimePeriodStatus.Cancelled => "İptal Edildi", _ => "Kesinleşti"
    };
    public static string Label(this OvertimeDeliveryStatus status) => status switch
    {
        OvertimeDeliveryStatus.Requested => "Çizelge bekleniyor",
        OvertimeDeliveryStatus.Issued => "İmzalı teslim bekleniyor", _ => "İK teslim aldı"
    };
}
