using System.Net;
using System.Text;
using System.Text.Json;
using DeepSeekHarnessLauncher;

int checks = 0;
void Check(bool value, string message)
{
    if (!value) throw new InvalidOperationException(message);
    checks++;
}

var handler = new FixtureHandler();
using var httpClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
var client = new DshModelRpcClient(httpClient);
string serviceUrl = "http://127.0.0.1:8787/?token=fixture-launch-token";
var payload = new
{
    settingsNs = "llm-pi-ai",
    request = new { provider = "fixture", baseURL = "https://example.invalid/v1", api = "openai-completions" }
};

var providers = new[] { "zeta", "deepseek-official", "alpha", "xiaomi", "ALPHA" };
Check(ModelProviderOrdering.Apply(providers, Array.Empty<string>())
    .SequenceEqual(new[] { "zeta", "deepseek-official", "alpha", "xiaomi" }),
    "initial provider order preserves the DSH catalog instead of alphabetizing IDs");
Check(ModelProviderOrdering.Apply(providers, new[] { "XIAOMI", "deleted", "zeta", "xiaomi" })
    .SequenceEqual(new[] { "xiaomi", "zeta", "deepseek-official", "alpha" }),
    "saved order keeps current IDs and appends new providers in catalog order");
var moved = new[] { "alpha", "zeta", "deepseek-official", "xiaomi" };
Check(ModelProviderOrdering.Apply(providers, moved).SequenceEqual(moved),
    "moving a provider persists across a catalog refresh");
Check(ModelProviderOrdering.Apply(Array.Empty<string>(), moved).Count == 0,
    "removed providers do not remain as stale rows");

for (int index = 0; index < 2; index++)
{
    JsonElement result = await client.CallAsync(serviceUrl, "llm/discoverModels", payload);
    Check(result.ValueKind == JsonValueKind.Array, "discovery returns value from DSH response envelope");
    Check(result[0].GetProperty("id").GetString() == "fixture-model", "discovery model is readable");
}
Check(handler.BootstrapCount == 2, "each RPC performs the root token exchange");
Check(handler.RpcCount == 2, "each operation reaches the DSH API endpoint");
foreach (JsonDocument request in handler.Requests)
{
    JsonElement envelope = request.RootElement;
    Check(envelope.GetProperty("type").GetString() == "client-request", "request envelope type");
    Check(envelope.GetProperty("method").GetString() == "llm/discoverModels", "request method matches route");
    Check(envelope.GetProperty("payload").GetProperty("args").TryGetProperty("settingsNs", out _), "DSH receives named arguments under args");
    Check(envelope.GetProperty("payload").EnumerateObject().Count() == 1, "payload contains exactly the args object required by DSH");
}

var mismatchHandler = new FixtureHandler { MismatchResponseId = true };
using var mismatchHttp = new HttpClient(mismatchHandler);
try
{
    await new DshModelRpcClient(mismatchHttp).CallAsync(serviceUrl, "llm/discoverModels", payload);
    throw new InvalidOperationException("mismatched RPC response was accepted");
}
catch (DshModelRpcException exception)
{
    Check(exception.Message.Contains("请求不匹配", StringComparison.Ordinal), "mismatched response is rejected");
}

var forbiddenHandler = new StaticStatusHandler(HttpStatusCode.Forbidden);
using var forbiddenHttp = new HttpClient(forbiddenHandler);
try
{
    await new DshModelRpcClient(forbiddenHttp).CallAsync(serviceUrl, "llm/discoverModels", payload);
    throw new InvalidOperationException("unauthorized DSH bootstrap was accepted");
}
catch (DshModelRpcException exception)
{
    Check(exception.Message.Contains("无法建立 DSH 本机管理会话", StringComparison.Ordinal), "bootstrap failure is reported without response content");
}

var queryTokenHandler = new FixtureHandler();
using var queryTokenHttp = new HttpClient(queryTokenHandler);
try
{
    await new DshModelRpcClient(queryTokenHttp).CallAsync("http://127.0.0.1:8787/path?token=fixture-launch-token", "settings/describe", new { });
    throw new InvalidOperationException("non-root service mount was accepted");
}
catch (DshModelRpcException exception)
{
    Check(exception.Message.Contains("本机授权地址", StringComparison.Ordinal), "only a local root service URL is accepted");
}

foreach (string code in new[] { "settings/conflict", "settings/rejected", "gateway/internal", "gateway/input-invalid", "gateway/service-unavailable", "secret-unknown-code" })
{
    using var failureHttp = new HttpClient(new FixtureHandler { FailureCode = code });
    try
    {
        await new DshModelRpcClient(failureHttp).CallAsync(serviceUrl, "llm/discoverModels", payload);
        throw new InvalidOperationException("RPC failure accepted");
    }
    catch (DshModelRpcException exception)
    {
        Check(exception.Message.Contains("llm/discoverModels"), "safe failure identifies operation");
        Check(!exception.Message.Contains("private-api-key") && !exception.Message.Contains("secret-url"), "server error message and details are not exposed");
        Check(code == "secret-unknown-code" ? !exception.Message.Contains(code) : exception.Message.Contains(code), "only known diagnostic codes are shown");
    }
}
using (var nullPayloadHttp = new HttpClient(new FixtureHandler { OmitValue = true }))
{
    JsonElement absent = await new DshModelRpcClient(nullPayloadHttp).CallAsync(serviceUrl, "llm/discoverModels", null);
    Check(absent.ValueKind == JsonValueKind.Null, "void response safely returns null");
}

foreach (string invalid in new[] {
    "https://example.invalid/?token=fixture", "http://user@localhost:8787/",
    "http://localhost:8787/?token=", "http://localhost:8787/?token=one&token=two",
    "http://localhost:8787/?other=value", "http://localhost:8787/#fragment",
    "http://localhost:8787/other/../?token=fixture", "http://localhost:8787/?token=one#fragment"
})
{
    try
    {
        await new DshModelRpcClient(queryTokenHttp).GetModelCatalogAsync(invalid);
        throw new InvalidOperationException("invalid local root accepted");
    }
    catch (DshModelRpcException ex)
    {
        Check(!ex.Message.Contains(invalid) && queryTokenHandler.BootstrapCount == 0,
            "invalid local root rejected before network, no input echoed");
    }
}
foreach (string kind in new[] { "current", "clean", "legacy", "missing", "denied", "network", "write" })
{
    var transport = new CatalogHandler(kind);
    using var http = new HttpClient(transport);
    var models = new DshModelRpcClient(http);
    string root = kind == "clean" ? "http://localhost:8787/" : serviceUrl;
    try
    {
        JsonElement result = kind == "write"
            ? await models.CallAsync(root, "settings/mutate", new { })
            : await models.GetModelCatalogAsync(root);
        Check(kind is "current" or "clean" or "legacy" or "missing", "no false success");
        Check(result.GetProperty("groups").GetArrayLength() == 0, "catalog response shape");
        Check(transport.Methods.SequenceEqual(kind is "legacy" or "missing"
            ? new[] { "models/catalog", "session/modelCatalog" }
            : new[] { "models/catalog" }), "only retry when catalog endpoint unavailable");
    }
    catch (DshModelRpcException ex)
    {
        Check(kind is "denied" or "network" or "write", "unexpected catalog failure");
        Check(!ex.ToString().Contains("fixture-launch-token"), "safe transport errors");
        Check(transport.Methods.Count == (kind == "network" ? 0 : 1), "never retry credentials, writes, or network errors");
    }
}

Console.WriteLine($"PASS: {checks} model RPC transport assertions");

sealed class CatalogHandler(string kind) : HttpMessageHandler
{
    public List<string> Methods { get; } = new();
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.Method == HttpMethod.Get)
        {
            if (request.RequestUri.AbsolutePath != "/" || request.RequestUri.Query !=
                (kind == "clean" ? "" : "?token=fixture-launch-token"))
                throw new InvalidOperationException("invalid bootstrap");
            if (kind == "network") throw new HttpRequestException(request.RequestUri.AbsoluteUri);
            return new HttpResponseMessage(kind == "clean" ? HttpStatusCode.OK : HttpStatusCode.SeeOther);
        }
        var text = await request.Content.ReadAsStringAsync(token);
        using var body = JsonDocument.Parse(text);
        string method = body.RootElement.GetProperty("method").GetString();
        if (request.Method != HttpMethod.Post || request.RequestUri.PathAndQuery != "/api/" + method
            || request.Headers.Referrer != null || text.Contains("fixture-launch-token"))
            throw new InvalidOperationException("API must not receive launch credentials");
        Methods.Add(method);
        if (kind == "denied") return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        if (kind == "write" || (kind == "legacy" && Methods.Count == 1))
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        object result = kind == "missing" && Methods.Count == 1
            ? new { ok = false, error = new { code = "gateway/method-unavailable" } }
            : new { ok = true, value = new { groups = Array.Empty<object>() } };
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                type = "server-response", rpcId = body.RootElement.GetProperty("rpcId").GetString(), result
            }), Encoding.UTF8, "application/json")
        };
    }
}

sealed class FixtureHandler : HttpMessageHandler
{
    public int BootstrapCount { get; private set; }
    public int RpcCount { get; private set; }
    public List<JsonDocument> Requests { get; } = new();
    public bool MismatchResponseId { get; set; }
    public string FailureCode { get; set; }
    public bool OmitValue { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method == HttpMethod.Get)
        {
            BootstrapCount++;
            if (request.RequestUri.AbsolutePath != "/" || request.RequestUri.Query != "?token=fixture-launch-token")
                throw new InvalidOperationException("bootstrap must exchange the launch token at the root only");
            var redirect = new HttpResponseMessage(HttpStatusCode.SeeOther);
            redirect.Headers.Location = new Uri("./", UriKind.Relative);
            redirect.Headers.TryAddWithoutValidation("Set-Cookie", "dsh-session=fixture-session; Path=/; HttpOnly; SameSite=Strict");
            return redirect;
        }

        if (request.Method != HttpMethod.Post) throw new InvalidOperationException("unexpected HTTP method");
        RpcCount++;
        if (request.RequestUri.AbsolutePath != "/api/llm/discoverModels")
            throw new InvalidOperationException("unexpected DSH API path");
        if (!String.IsNullOrEmpty(request.RequestUri.Query))
            throw new InvalidOperationException("launch token must not be copied to the API URL");
        using JsonDocument body = JsonDocument.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        Requests.Add(JsonDocument.Parse(body.RootElement.GetRawText()));
        JsonElement envelope = body.RootElement;
        JsonElement rpcPayload = envelope.GetProperty("payload");
        if (rpcPayload.EnumerateObject().Count() != 1 || rpcPayload.GetProperty("args").ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Remote payload must contain exactly one plain-object args field");
        string rpcId = envelope.GetProperty("rpcId").GetString();
        var responseValue = new[] { new { id = "fixture-model", name = "Fixture model" } };
        object response = new
        {
            type = "server-response",
            rpcId = MismatchResponseId ? "different-request-id" : rpcId,
            result = FailureCode != null
                ? (object)new { ok = false, error = new { code = FailureCode, message = "private-api-key", details = new { url = "secret-url" } } }
                : OmitValue ? new { ok = true } : (object)new { ok = true, value = responseValue }
        };
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(response), Encoding.UTF8, "application/json")
        };
    }
}

sealed class StaticStatusHandler : HttpMessageHandler
{
    private readonly HttpStatusCode _statusCode;
    public StaticStatusHandler(HttpStatusCode statusCode) => _statusCode = statusCode;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(new HttpResponseMessage(_statusCode));
}


