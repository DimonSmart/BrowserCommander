using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using BrowserCommander.Contracts;
using BrowserCommanderServer;
using ModelContextProtocol.Protocol;
using Xunit;

namespace BrowserCommanderServer.Tests;

public sealed class BrowserAutomationMcpToolsTests
{
    [Fact]
    public async Task PageEvaluate_UsesAgentDefaultTimeout_WhenTimeoutIsOmitted()
    {
        var service = new CapturingAutomationService
        {
            Agents =
            [
                new BrowserAgentStatus
                {
                    AgentId = "agent-1",
                    DefaultCommandTimeoutMs = 45000
                }
            ],
            Pages =
            [
                new BrowserPageSummary
                {
                    PageId = "page:agent-1:7",
                    AgentId = "agent-1",
                    ReportedAgentId = "agent-1",
                    TabId = 7,
                    Active = true,
                    Title = "Index",
                    Url = "https://example.test/"
                }
            ],
            NextResult = new BrowserAutomationResult
            {
                Success = true,
                ValueJson = "{\"width\":390}"
            }
        };

        var result = await BrowserAutomationMcpTools.PageEvaluate(
            pageId: "current",
            expression: "window.innerWidth",
            timeoutMs: 0,
            services: new TestServiceProvider(service));

        Assert.True(result.Success);
        Assert.NotNull(service.LastCommand);
        Assert.Equal("agent-1", service.LastCommand!.AgentId);
        Assert.Equal(7, service.LastCommand.TabId);
        Assert.Equal(BrowserCommandActions.ExecutePlan, service.LastCommand.Action);
        Assert.Equal(45000, service.LastCommand.TimeoutMs);

        var step = Assert.Single(service.LastCommand.Plan!.Steps);
        Assert.Equal(BrowserExecutionStepKinds.Debugger, step.Kind);
        Assert.Equal(BrowserExecutionOperations.Evaluate, step.Operation);
        Assert.Equal("window.innerWidth", step.Script);
    }

    [Fact]
    public async Task PageEvaluate_UsesExplicitTimeout_WhenProvided()
    {
        var service = new CapturingAutomationService
        {
            Agents =
            [
                new BrowserAgentStatus
                {
                    AgentId = "agent-1",
                    DefaultCommandTimeoutMs = 45000
                }
            ],
            Pages =
            [
                new BrowserPageSummary
                {
                    PageId = "page:agent-1:7",
                    AgentId = "agent-1",
                    ReportedAgentId = "agent-1",
                    TabId = 7,
                    Active = true
                }
            ]
        };

        await BrowserAutomationMcpTools.PageEvaluate(
            pageId: "current",
            expression: "window.innerWidth",
            timeoutMs: 1200,
            services: new TestServiceProvider(service));

        Assert.NotNull(service.LastCommand);
        Assert.Equal(1200, service.LastCommand!.TimeoutMs);
    }

    [Fact]
    public async Task PageEvaluate_FallsBackToPackagedDefaultTimeout_WhenAgentDefaultIsUnavailable()
    {
        var service = new CapturingAutomationService
        {
            Pages =
            [
                new BrowserPageSummary
                {
                    PageId = "page:agent-1:7",
                    AgentId = "agent-1",
                    ReportedAgentId = "agent-1",
                    TabId = 7,
                    Active = true
                }
            ]
        };

        await BrowserAutomationMcpTools.PageEvaluate(
            pageId: "current",
            expression: "window.innerWidth",
            timeoutMs: 0,
            services: new TestServiceProvider(service));

        Assert.NotNull(service.LastCommand);
        Assert.Equal(BrowserCommandDefaults.TimeoutMs, service.LastCommand!.TimeoutMs);
    }

    [Fact]
    public async Task PageFindLocators_NormalizesNonPositiveLimitToDefault()
    {
        var service = new CapturingAutomationService
        {
            Pages =
            [
                new BrowserPageSummary
                {
                    PageId = "page:agent-1:7",
                    AgentId = "agent-1",
                    ReportedAgentId = "agent-1",
                    TabId = 7,
                    Active = true
                }
            ],
            NextResult = new BrowserAutomationResult
            {
                Success = true,
                ValueJson = "[]"
            }
        };

        var result = await BrowserAutomationMcpTools.PageFindLocators(
            pageId: "current",
            query: "button 1",
            onlyVisible: true,
            interactiveOnly: false,
            limit: 0,
            timeoutMs: 0,
            services: new TestServiceProvider(service));

        Assert.True(result.Success);
        var step = Assert.Single(service.LastCommand!.Plan!.Steps);
        Assert.Equal(100, step.Limit);
        Assert.True(step.OnlyVisible);
        Assert.False(step.InteractiveOnly);
    }

    [Fact]
    public async Task PageTitle_ReturnsValidationFailure_WhenPageIdIsInvalid()
    {
        var result = await BrowserAutomationMcpTools.PageTitle(
            pageId: "not-a-page-id",
            services: new TestServiceProvider(new CapturingAutomationService()));

        Assert.False(result.Success);
        Assert.Equal(BrowserCommandErrorCodes.ValidationFailed, result.ErrorCode);
        Assert.Contains("Invalid pageId", result.Error);
    }

    [Fact]
    public async Task PageSetViewportPreset_ReturnsValidationFailure_WhenPresetIsUnknown()
    {
        var result = await BrowserAutomationMcpTools.PageSetViewportPreset(
            pageId: "page:agent-1:7",
            preset: "unknown-device",
            services: new TestServiceProvider(new CapturingAutomationService()));

        Assert.False(result.Success);
        Assert.Equal(BrowserCommandErrorCodes.ValidationFailed, result.ErrorCode);
        Assert.Contains("Unknown viewport preset", result.Error);
    }

    [Theory]
    [InlineData("png", "image/png")]
    [InlineData("jpeg", "image/jpeg")]
    [InlineData("webp", "image/webp")]
    public async Task PageScreenshot_SerializesOriginalBytesAsBase64WithoutDoubleEncoding(
        string format,
        string expectedMimeType)
    {
        // Include non-UTF8 bytes, zero bytes and values that would be corrupted
        // if ImageContentBlock.Data were populated with raw screenshot bytes.
        byte[] screenshotBytes =
        [
            0x00, 0x01, 0x7f, 0x80, 0xff, 0xfe, 0x89, 0x50,
            0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0xf0, 0x9f
        ];
        var service = new CapturingAutomationService
        {
            NextResult = new BrowserAutomationResult
            {
                Success = true,
                ScreenshotBase64 = Convert.ToBase64String(screenshotBytes)
            }
        };

        var result = await BrowserAutomationMcpTools.PageScreenshot(
            pageId: "page:agent-1:7",
            format: format,
            services: new TestServiceProvider(service));

        Assert.False(result.IsError);
        var image = Assert.IsType<ImageContentBlock>(Assert.Single(result.Content!));
        Assert.Equal(expectedMimeType, image.MimeType);
        Assert.Equal(screenshotBytes, image.DecodedData.ToArray());

        // Test the full polymorphic MCP wire representation, not the concrete
        // ImageContentBlock serialization (which uses different JSON converters).
        var json = JsonSerializer.Serialize(result, McpJsonUtilities.DefaultOptions);
        using var document = JsonDocument.Parse(json);
        var wireImage = Assert.Single(document.RootElement.GetProperty("content").EnumerateArray());
        Assert.Equal("image", wireImage.GetProperty("type").GetString());
        Assert.Equal(expectedMimeType, wireImage.GetProperty("mimeType").GetString());
        var base64 = wireImage.GetProperty("data").GetString();
        Assert.NotNull(base64);
        Assert.Equal(Convert.ToBase64String(screenshotBytes), base64);
        Assert.Equal(screenshotBytes, Convert.FromBase64String(base64));

        var roundTrip = JsonSerializer.Deserialize<CallToolResult>(
            json, McpJsonUtilities.DefaultOptions);
        Assert.NotNull(roundTrip);
        var decodedImage = Assert.IsType<ImageContentBlock>(Assert.Single(roundTrip.Content));
        Assert.Equal(expectedMimeType, decodedImage.MimeType);
        Assert.Equal(screenshotBytes, decodedImage.DecodedData.ToArray());
    }

    [Fact]
    public async Task PageScreenshot_ReturnsError_WhenDataIsInvalid()
    {
        var service = new CapturingAutomationService
        {
            NextResult = new BrowserAutomationResult
            {
                Success = true,
                ScreenshotBase64 = "!!!not-base64!!!"
            }
        };

        var result = await BrowserAutomationMcpTools.PageScreenshot(
            pageId: "page:agent-1:7",
            format: "png",
            services: new TestServiceProvider(service));

        Assert.True(result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content!));
        Assert.Contains("invalid image data", text.Text, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class TestServiceProvider : IServiceProvider
    {
        private readonly IBrowserAutomationService _service;

        public TestServiceProvider(IBrowserAutomationService service)
        {
            _service = service;
        }

        public object? GetService(Type serviceType)
        {
            return serviceType == typeof(IBrowserAutomationService)
                ? _service
                : null;
        }
    }

    private sealed class CapturingAutomationService : IBrowserAutomationService
    {
        public IReadOnlyCollection<BrowserAgentStatus> Agents { get; set; } = [];

        public IReadOnlyCollection<BrowserPageSummary> Pages { get; set; } = [];

        public BrowserAutomationResult NextResult { get; set; } = new()
        {
            Success = true
        };

        public BrowserAutomationCommand? LastCommand { get; private set; }

        public BrowserSyncAcknowledgement RegisterAgent(string connectionId, BrowserAgentRegistration registration)
        {
            return new BrowserSyncAcknowledgement();
        }

        public BrowserSyncAcknowledgement UpdateTabs(string connectionId, BrowserAgentTabsUpdate update)
        {
            return new BrowserSyncAcknowledgement();
        }

        public bool AcceptCommand(string connectionId, string commandId) => true;

        public void ReportCommandFinished(string connectionId, string commandId) { }

        public void CompleteCommand(string connectionId, BrowserAutomationResult result)
        {
        }

        public void RemoveConnection(string connectionId)
        {
        }

        public IReadOnlyCollection<BrowserAgentStatus> GetAgents() => Agents;

        public IReadOnlyCollection<BrowserPageSummary> GetPages() => Pages;

        public Task<BrowserAutomationResult> ExecuteCommandAsync(
            BrowserAutomationCommand command,
            CancellationToken cancellationToken)
        {
            LastCommand = command;
            return Task.FromResult(NextResult);
        }
    }
}
