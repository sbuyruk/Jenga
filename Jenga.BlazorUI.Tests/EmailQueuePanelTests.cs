using System.Net;
using System.Reflection;
using Jenga.BlazorUI.Components.Pages.Admin;
using Jenga.DataAccess.Services.Common;
using Jenga.Models.Common;
using Jenga.Utility.Results;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Jenga.BlazorUI.Tests;

public sealed class EmailQueuePanelTests
{
    private sealed class QueueStub(bool manage) : IEmailQueueAdminService
    {
        public List<MailRetry> Retried { get; } = [];
        public List<string> Tests { get; } = [];
        public TestMailProfile? Profile { get; set; }
        public MailFilter Filter { get; private set; }
        public MailSource Source { get; private set; }
        public string? Search { get; private set; }
        public Task<Result<MailList>> ListAsync(MailFilter filter, string? search, int page, MailSource source = MailSource.All, CancellationToken ct = default)
        {
            Source = source;
            Filter = filter;
            Search = search;
            var time = new DateTime(2026, 12, 23, 8, 15, 0, DateTimeKind.Utc);
            if (source == MailSource.PortalApps)
            {
                MailRow meeting = new(77, "", "", "", EmailStatus.Failed, 8, time, time, time, false,
                    "SMTP 451 · Bağlantı hatası", "PortalApps", "Meeting", 175, 2);
                return Task.FromResult(Result.Success(new MailList([meeting], 0, 0, 1, 0, 1, manage, Profile)));
            }
            MailRow Row(int id, EmailStatus status, bool retry = false) =>
                new(id, "General", $"user{id}@example.org", $"Test <{id}>", status, 8, time, time, time, retry,
                    id switch { 1 => "SMTP 550 · Alıcı reddedildi.", 5 => "Bağlantı zaman aşımına uğradı.", _ => null });
            List<MailRow> rows = [Row(1, EmailStatus.Failed, true), Row(2, EmailStatus.Failed), Row(3, EmailStatus.Failed, true)];
            if (filter == MailFilter.All)
                rows.AddRange([Row(4, EmailStatus.Sent), Row(5, EmailStatus.Pending), Row(6, EmailStatus.Processing)]);
            return Task.FromResult(Result.Success(new MailList(rows, 2, 1, 3, 0, 1, manage, Profile)));
        }

        public Task<Result<int>> EnqueueTestAsync(string recipient, CancellationToken ct = default)
        {
            if (recipient == "invalid")
                return Task.FromResult(Result.Failure<int>(Error.Validation("Tek bir geçerli e-posta adresi girin.")));
            Tests.Add(recipient);
            return Task.FromResult(Result.Success(42));
        }

        public Task<Result> RetryAsync(IReadOnlyCollection<MailRetry> selection, CancellationToken ct = default)
        {
            Retried.AddRange(selection);
            return Task.FromResult(Result.Success());
        }
    }

    private sealed class Capture : IComponentActivator
    {
        public EmailQueuePanel Panel { get; private set; } = null!;
        public IComponent CreateInstance(Type componentType)
        {
            var component = (IComponent)Activator.CreateInstance(componentType)!;
            if (component is EmailQueuePanel panel) Panel = panel;
            return component;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FiltersAndSelectionRespectManagePermissionAndRequireConfirmation(bool manage)
    {
        var capture = new Capture();
        var queue = new QueueStub(manage);
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IEmailQueueAdminService>(queue).AddSingleton<IComponentActivator>(capture)
            .BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.RenderComponentAsync<EmailQueuePanel>();
            string Html() => WebUtility.HtmlDecode(root.ToHtmlString());
            var panel = capture.Panel;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            async Task Call(string method, params object[] args)
            {
                if (typeof(EmailQueuePanel).GetMethod(method, flags)!.Invoke(panel, args) is Task work)
                    await work;
                await panel.SetParametersAsync(ParameterView.Empty);
            }
            Assert.Contains("Gönderildi", Html());
            Assert.Contains("Gönderiliyor", Html());
            Assert.Contains("bg-danger-subtle", Html());
            Assert.Contains("bi-clock", Html());
            Assert.Contains("Sonraki deneme", Html());
            Assert.Contains("SMTP 550 · Alıcı reddedildi.", Html());
            Assert.Contains("Bağlantı zaman aşımına uğradı.", Html());
            Assert.Contains("Bu kayıt için hata nedeni saklanmamış.", Html());
            Assert.Contains("23.12.2026 11:15", Html());
            Assert.Contains("Test &lt;1&gt;", root.ToHtmlString());
            Assert.Contains("tekrar gönderime uygun değil", Html());
            Assert.DoesNotContain("Test E-postası Gönder", Html());
            Assert.Equal(MailSource.All, queue.Source);
            Assert.Contains("Kaynak uygulama", Html());
            await Call("SelectSource", MailSource.PortalApps);
            Assert.Equal(MailSource.PortalApps, queue.Source);
            Assert.Contains("Toplantı #175", Html());
            Assert.Contains("2 alıcı için teslim kaydı", Html());
            Assert.Contains("SMTP 451 · Bağlantı hatası", Html());
            Assert.DoesNotContain("Tekrar gönder", Html());
            await Call("SelectSource", MailSource.Jenga);
            await Call("ShowTest");
            await Call("ConfirmTestAsync");
            Assert.Empty(queue.Tests);
            typeof(EmailQueuePanel).GetField("_input", flags)!.SetValue(panel, " user ");
            await Call("SearchAsync");
            Assert.Equal("user", queue.Search);
            await Call("SelectFilter", MailFilter.Failed);
            Assert.Equal(MailFilter.Failed, queue.Filter);
            Assert.DoesNotContain("user4@example.org", Html());
            if (!manage)
            {
                Assert.DoesNotContain("Tekrar gönder", Html());
                Assert.DoesNotContain("Seçilenleri tekrar gönder", Html());
                return;
            }
            await Call("TogglePage", new ChangeEventArgs { Value = true });
            Assert.Contains("Seçilenleri tekrar gönder (2)", Html());
            var rows = ((MailList)typeof(EmailQueuePanel).GetField("_list", flags)!.GetValue(panel)!).Rows;
            await Call("ShowConfirmation", rows);
            Assert.Contains("Kuyruğa al", Html());
            await Call("CloseConfirmation");
            Assert.Empty(queue.Retried);
            await Call("ShowConfirmation", rows.Take(1));
            Assert.Contains("E-postayı tekrar gönder", Html());
            await Call("CloseConfirmation");
            Assert.Empty(queue.Retried);
            await Call("ShowConfirmation", rows);
            await Call("RetryAsync");
            Assert.Equal(new int[] { 1, 3 }, queue.Retried.Select(x => x.Id));
            Assert.Contains("2 e-posta yeniden kuyruğa alındı.", Html());
            queue.Profile = new("Ayşe Test", "admin@example.org");
            await Call("LoadAsync", 1);
            Assert.Contains("Test E-postası Gönder", Html());
            await Call("ShowTest");
            Assert.Contains("admin@example.org", Html());
            Assert.Contains("Sayın Ayşe Test,", Html());
            Assert.Contains("Onayla ve kuyruğa al", Html());
            await Call("CloseConfirmation");
            await Call("ConfirmTestAsync");
            Assert.Empty(queue.Tests);
            await Call("ShowTest");
            await Call("ChangeTestRecipient", new ChangeEventArgs { Value = "invalid" });
            await Call("ConfirmTestAsync");
            Assert.Contains("Tek bir geçerli e-posta adresi girin.", Html());
            Assert.Empty(queue.Tests);
            await Call("ChangeTestRecipient", new ChangeEventArgs { Value = "other@example.org" });
            Assert.Contains("Merhaba,", Html());
            Assert.DoesNotContain("Sayın Ayşe Test,", Html());
            await Call("ConfirmTestAsync");
            await Call("ConfirmTestAsync");
            Assert.Equal("other@example.org", Assert.Single(queue.Tests));
            Assert.Equal("", queue.Search);
            Assert.Equal(MailSource.All, queue.Source);
            Assert.DoesNotContain("value=\"#42\"", Html());
            Assert.Equal(MailFilter.All, queue.Filter);
            Assert.Contains("Kayıt #42", Html());
            Assert.DoesNotContain("Onayla ve kuyruğa al", Html());
        });
    }
}
