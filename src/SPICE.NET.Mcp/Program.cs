using System.Text.Json;
using System.Text.Json.Nodes;
using AIKernel.Dtos.Capabilities;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SpiceNet.Capability;

namespace SpiceNet.Mcp;

internal static class Program
{
    private static readonly SpiceInvoker Module = new();

    private static readonly Tool[] Tools =
    [
        Describe("spice.time", "Convert the selected UTC epoch to a time scale. Supply a registered set and query {target,maxIterations}."),
        Describe("spice.coordinates", "Convert a point between coordinate representations. Supply point and target; use km and radians."),
        Describe("spice.frame", "Transform a position in km at the selected epoch. Supply a registered set and query {from,to,positionKm}."),
        Describe("spice.spk", "Find target relative to observer at the selected epoch. Supply a registered set and query {targetNaifId,observerNaifId,frameNaifId,correction}. Units are km and km/s."),
        Describe("spice.pck", "Query PCK radii, GM, pole, meridian or IAU rotation. Supply a registered set, ordered text selection and query."),
        Describe("spice.sclk", "Convert a type 1 spacecraft clock. Supply a registered set, ordered text selection and clock query."),
        Describe("spice.window", "Compute union, intersection, difference or membership of closed ET intervals. Supply operation and the applicable operands.")
    ];

    private static Tool Describe(string name, string description) => new()
    {
        Name = name,
        Description = description,
        InputSchema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { request = new { type = "object", description = "SPICE.NET Capability request object." } },
            required = new[] { "request" },
            additionalProperties = false
        })
    };

    private static async ValueTask<CallToolResult> Call(RequestContext<CallToolRequestParams> context, CancellationToken token)
    {
        var call = context.Params;
        if (call is null || !Tools.Any(tool => tool.Name == call.Name))
            throw new McpProtocolException("Unknown SPICE.NET tool.", McpErrorCode.InvalidParams);
        if (call.Arguments is not { Count: 1 } || !call.Arguments.TryGetValue("request", out var request)
            || request.ValueKind != JsonValueKind.Object)
            return Error("InvalidArguments");

        var input = new CapabilityInvocationRequest(Guid.NewGuid().ToString("N"), "spice.net", call.Name,
            new Dictionary<string, string> { ["request"] = request.GetRawText() }, null, null,
            new Dictionary<string, string>());
        var result = await Module.InvokeAsync(input, token);
        if (!result.Succeeded) return Error(result.ErrorCode ?? "InternalError");
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = result.Metadata["response"] }],
            Meta = new JsonObject { ["outputHash"] = result.OutputHash, ["replayLogHash"] = result.ReplayLogHash }
        };
    }

    private static CallToolResult Error(string code) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = JsonSerializer.Serialize(new { error = code }) }]
    };

    public static async Task Main()
    {
        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "SPICE.NET", Version = "0.1.0" },
            Capabilities = new ServerCapabilities { Tools = new ToolsCapability() },
            Handlers = new McpServerHandlers
            {
                ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = Tools }),
                CallToolHandler = Call
            }
        };
        await using var server = McpServer.Create(new StdioServerTransport(options), options);
        await server.RunAsync();
    }
}
