using System.Text.RegularExpressions;
using Jenga.DataAccess.Data;
using Jenga.Models.Common;
using Jenga.Models.IKYS;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Jenga.Overtime.Tests;

public sealed class OvertimeSchemaTests
{
    [Fact]
    public void SharedMailMappingUsesPortalTablesAndInstallationCheckIsReadOnly()
    {
        using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlServer("Server=unused;Database=unused;Integrated Security=true;TrustServerCertificate=true").Options);
        var script = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "EmailQueue.sql"));
        Assert.DoesNotMatch(@"(?i)\b(CREATE|ALTER|DROP|INSERT|UPDATE|DELETE|MERGE)\b", script);
        var outbox = db.Model.FindEntityType(typeof(QueuedEmail))!;
        var delivery = db.Model.FindEntityType(typeof(EmailDelivery))!;
        Assert.Equal("PortalToplantiOutbox_Table", outbox.GetTableName());
        Assert.Equal("PortalToplantiDelivery_Table", delivery.GetTableName());
        foreach (var model in new[] { outbox, delivery })
        {
            Assert.Contains(model.GetTableName()!, script);
            foreach (var column in model.GetProperties())
                Assert.Contains($"'{column.GetColumnName()}'", script);
        }
        var sql = db.EmailQueue.Where(m => m.Status == EmailStatus.Processing).ToQueryString();
        foreach (var token in new[] { "JENGA", "HtmlEmail", "Processing", "[Payload]", "[NextAttemptUtc]", "[AttemptCount]" })
            Assert.Contains(token, sql);
    }

    [Fact]
    public void DeploymentScriptContainsEveryMappedOvertimeColumn()
    {
        using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlServer("Server=unused;Database=unused;Integrated Security=true;TrustServerCertificate=true").Options);
        var script = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Overtime.sql"));
        foreach (var entity in db.Model.GetEntityTypes().Where(x => x.ClrType.Namespace == typeof(OvertimeEntry).Namespace &&
            (x.ClrType.Name.StartsWith("Overtime") || x.ClrType == typeof(AlternativeUnit))))
        {
            var table = entity.GetTableName()!;
            var definition = Regex.Match(script, $@"CREATE TABLE dbo\.{Regex.Escape(table)}\s*\((.*?)\r?\n\);", RegexOptions.Singleline);
            Assert.True(definition.Success, $"Missing table: {table}");
            var store = Microsoft.EntityFrameworkCore.Metadata.StoreObjectIdentifier.Table(table, entity.GetSchema());
            foreach (var property in entity.GetProperties())
            {
                var column = property.GetColumnName(store)!;
                Assert.Matches($@"\b{Regex.Escape(column)}\s+(?:int|bit|date|datetime2|nvarchar|varbinary|rowversion)\b", definition.Groups[1].Value);
            }
        }
        Assert.Contains("Version rowversion NOT NULL", script);
        Assert.Contains("BEGIN TRANSACTION", script);
        Assert.Contains("IF OBJECT_ID", script);
    }
}
