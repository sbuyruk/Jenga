using System.Net;
using Jenga.BlazorUI.Components.Common;
using Jenga.BlazorUI.Services.Common;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Jenga.BlazorUI.Tests;

public sealed class DeleteConfirmationModalTests
{
    [Theory]
    [InlineData("Vazgeç", 0)]
    [InlineData("Sil", 1)]
    public async Task OnlyExplicitConfirmationDeletes(string button, int expectedCalls)
    {
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IModalService, ModalService>().BuildServiceProvider();
        await using var renderer = new ModalRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = renderer.BeginRenderingComponent(typeof(ModalComponent), ParameterView.Empty);
            await root.QuiescenceTask;
            var calls = 0;
            await services.GetRequiredService<IModalService>().Show(new ModalRequest
            {
                Title = "Taslak fazla mesai kaydı silinsin mi?",
                Message = "03.12.2026 tarihli fazla mesai kaydınız kalıcı olarak silinecek.",
                OnDeleteConfirmed = EventCallback.Factory.Create(this, () => { calls++; })
            });
            var html = WebUtility.HtmlDecode(root.ToHtmlString());
            Assert.Contains("03.12.2026", html);
            Assert.Contains("role=\"dialog\"", html);
            Assert.Equal(0, calls);
            await renderer.ClickButtonAsync(button);
            Assert.Equal(expectedCalls, calls);
            Assert.DoesNotContain("role=\"dialog\"", root.ToHtmlString());
        });
    }

#pragma warning disable BL0006
    private sealed class ModalRenderer(IServiceProvider services, ILoggerFactory logger) : StaticHtmlRenderer(services, logger)
    {
        protected override IComponent ResolveComponentForRenderMode(Type componentType, int? parentComponentId,
            IComponentActivator activator, IComponentRenderMode mode) => activator.CreateInstance(componentType);

        public Task ClickButtonAsync(string label)
        {
            var frames = GetCurrentRenderTreeFrames(0);
            for (var i = 0; i < frames.Count; i++)
            {
                var element = frames.Array[i];
                if (element.FrameType != RenderTreeFrameType.Element || element.ElementName != "button") continue;
                var children = frames.Array.AsSpan(i + 1, element.ElementSubtreeLength - 1).ToArray();
                if (children.Any(x => x.FrameType switch
                    {
                        RenderTreeFrameType.Text => x.TextContent.Trim() == label,
                        RenderTreeFrameType.Markup => WebUtility.HtmlDecode(x.MarkupContent).Trim() == label,
                        _ => false
                    }))
                {
                    var click = children.Single(x => x.FrameType == RenderTreeFrameType.Attribute && x.AttributeName == "onclick");
                    return DispatchEventAsync(click.AttributeEventHandlerId, null, new MouseEventArgs());
                }
            }
            throw new InvalidOperationException($"Düğme bulunamadı: {label}");
        }
    }
#pragma warning restore BL0006
}
