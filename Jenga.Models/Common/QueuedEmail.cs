using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Jenga.Models.Common;

// Shared with PortalApps. The SharePoint timer job owns delivery and all SMTP state transitions.
public enum EmailStatus { Pending, Processing, Sent, Failed, Cancelled, Waiting }

[Table("PortalToplantiOutbox_Table")]
public sealed class QueuedEmail
{
    public const string Source = "JENGA";
    public const string Kind = "HtmlEmail";
    public const string PortalSource = "PortalApps";
    public const string MeetingKind = "Meeting";
    public const string CalendarKind = "CalendarEmail";
    public const int MaxAttempts = 8;

    public int Id { get; set; }
    public int? MeetingId { get; set; }
    [MaxLength(32)] public string SourceApp { get; set; } = Source;
    [MaxLength(32)] public string MessageKind { get; set; } = Kind;
    [MaxLength(80)] public required string Topic { get; set; }
    public int? BatchId { get; set; }
    [MaxLength(320)] public required string Recipient { get; set; }
    [MaxLength(512)] public string? RecipientName { get; set; }
    [MaxLength(500)] public required string Subject { get; set; }
    [Column("Payload")] public required string HtmlBody { get; set; }
    public EmailStatus Status { get; set; }
    [Column("AttemptCount")] public int Attempts { get; set; }
    [MaxLength(2000)] public string? LastError { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
    [Column("NextAttemptUtc")] public DateTime AvailableUtc { get; set; }
    public Guid? LeaseId { get; set; }
    public DateTime? LeaseUntilUtc { get; set; }
    public DateTime? SentUtc { get; set; }
    public bool StopRequested { get; set; }
    public int? DependsOnOutboxId { get; set; }
    [MaxLength(256)] public string UserLogin { get; set; } = Source;
    [MaxLength(256)] public string WebPart { get; set; } = Source;
    [MaxLength(1024)] public string PagePath { get; set; } = "";
    public Guid OperationId { get; set; } = Guid.NewGuid();
}

[Table("PortalToplantiDelivery_Table")]
public sealed class EmailDelivery
{
    public int OutboxId { get; set; }
    [MaxLength(320)] public required string Recipient { get; set; }
    public DateTime SentUtc { get; set; }
}
