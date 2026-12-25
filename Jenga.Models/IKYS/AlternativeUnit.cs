using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Jenga.Models.Sistem;

namespace Jenga.Models.IKYS;

public enum AssignmentScope { Overtime = 1 }

// Replacing an assignment retires the original row, preserving its dates and audit trail.
[Table("PersonelAlternatifBirim_Table")]
public sealed class AlternativeUnit : BaseModel
{
    public int PersonelId { get; set; }
    public int UnitId { get; set; }
    public AssignmentScope Scope { get; set; }
    [Column(TypeName = "date")] public DateTime StartDate { get; set; }
    [Column(TypeName = "date")] public DateTime? EndDate { get; set; }
    [ConcurrencyCheck] public bool IsActive { get; set; } = true;
    public int? PreviousId { get; set; }
}

public sealed record AssignmentPerson(int Id, string Name, int SicilNo, int? UnitId, string? UnitName);
public sealed record AssignmentUnit(int Id, string Name, int ManagerId, string Manager);
public sealed record AssignmentRow(AlternativeUnit Assignment, string Person, int SicilNo, string? HomeUnit, string Unit);
public sealed record AssignmentAdminData(List<AssignmentPerson> People, List<AssignmentUnit> Units, List<AssignmentRow> Rows);
public sealed record AssignmentInput(int Id, int PersonelId, int UnitId, DateTime StartDate, DateTime? EndDate, string? Reason);
