using System.Net;
using System.Reflection;
using Jenga.BlazorUI.Components.IKYS;
using Jenga.BlazorUI.Services.Common;
using Jenga.DataAccess.Services.IKYS;
using Jenga.Models.Enums;
using Jenga.Models.IKYS;
using Jenga.Utility.Results;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Xunit;

namespace Jenga.BlazorUI.Tests;

public class PendingApprovalsAlertTests
{
    [Theory]
    [InlineData(false, 3, 2, false)]
    [InlineData(true, 0, 0, false)]
    [InlineData(true, 3, 0, true)]
    [InlineData(true, 0, 2, true)]
    [InlineData(true, 3, 2, true)]
    public async Task StartupAlertShowsOnlyCategoriesWithPendingWork(
        bool canView, int taskCount, int overtimeCount, bool shouldShow)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton(Stub<ICurrentUserService>((method, args) =>
        {
            Assert.Equal(nameof(ICurrentUserService.HasPermissionAsync), method);
            Assert.Equal(ModuleName.IKYS, args![0]);
            Assert.Equal(Operation.View, args[1]);
            return Task.FromResult(canView);
        }));
        services.AddSingleton(Stub<IGorevOnayService>((method, args) =>
        {
            Assert.True(canView);
            Assert.Equal(nameof(IGorevOnayService.CountPendingManagerApprovalsAsync), method);
            Assert.Equal(42, args![0]);
            return Task.FromResult(Result.Success(taskCount));
        }));
        services.AddSingleton(Stub<IOvertimeService>((method, _) =>
        {
            Assert.True(canView);
            Assert.Equal(nameof(IOvertimeService.CountPendingReviewsAsync), method);
            return Task.FromResult(Result.Success(overtimeCount));
        }));
        services.AddSingleton(Stub<IJSRuntime>((method, _) => throw new InvalidOperationException(method)));
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var parameters = ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(PendingApprovalsAlert.PersonelId)] = 42 });
            var root = await renderer.RenderComponentAsync<PendingApprovalsAlert>(parameters);
            return WebUtility.HtmlDecode(root.ToHtmlString());
        });
        Assert.Equal(shouldShow, html.Contains("<dialog"));
        if (shouldShow)
        {
            if (taskCount > 0)
                Assert.Matches($@"Yurt Dışı/Şehir Dışı Görevler</dt>\s*<dd[^>]*>{taskCount}</dd>", html);
            else
                Assert.DoesNotContain("Yurt Dışı/Şehir Dışı Görevler", html);
            if (overtimeCount > 0)
                Assert.Matches($@"Fazla Mesai İşlemleri</dt>\s*<dd[^>]*>{overtimeCount}</dd>", html);
            else
                Assert.DoesNotContain("Fazla Mesai İşlemleri", html);
            Assert.Contains("href=\"/ikys/pending-approvals\"", html);
            Assert.Contains("Bekleyen İşlemlere Git", html);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyOvertimeQueueIsVisibleRegardlessOfManagerRole(bool isManager)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton(Stub<IOvertimeService>((method, _) =>
        {
            Assert.Equal(nameof(IOvertimeService.GetPendingReviewsAsync), method);
            return Task.FromResult(Result.Success((isManager, new List<OvertimeEntry>())));
        }));
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.RenderComponentAsync<PendingOvertimeApprovals>();
            return WebUtility.HtmlDecode(root.ToHtmlString());
        });
        Assert.Contains("Onayınızı bekleyen fazla mesai kaydı bulunmuyor.", html);
    }

    private static T Stub<T>(Func<string, object?[]?, object?> handler) where T : class
    {
        var service = DispatchProxy.Create<T, ServiceStub>();
        ((ServiceStub)(object)service).Handler = handler;
        return service;
    }

    public class ServiceStub : DispatchProxy
    {
        public Func<string, object?[]?, object?> Handler { get; set; } = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Handler(method!.Name, args);
    }
}
