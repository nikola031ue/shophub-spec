using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using OpenTelemetry.Trace;
using ShopHub.Api.Observability;
using ShopHub.Api.Shops;

namespace ShopHub.Api.Tests.Integration.Postgres;

/// <summary>Trace listeners see the whole process, so nothing else may run at the same time.</summary>
[CollectionDefinition(nameof(TracingAlone), DisableParallelization = true)]
public sealed class TracingAlone;

/// <summary>A server that keeps what it is sent: a trace collector, or a shop.</summary>
public sealed class FakeServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly List<byte> _received = [];

    private FakeServer(WebApplication app) => _app = app;

    public Uri Url => new(_app.Urls.Single());

    public List<string> Requests { get; } = [];

    /// <summary>The <c>traceparent</c> of each request.</summary>
    public List<string> Parents { get; } = [];

    /// <summary>Every body received, as text: protobuf stores strings as they are.</summary>
    public string Text
    {
        get
        {
            lock (_received)
            {
                return Encoding.UTF8.GetString([.. _received]);
            }
        }
    }

    public static async Task<FakeServer> StartAsync(string answer = "")
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var server = new FakeServer(app);
        app.Run(async context =>
        {
            using var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body);
            lock (server._received)
            {
                server.Requests.Add($"{context.Request.Path} {context.Request.ContentType}");
                server.Parents.Add(context.Request.Headers.TraceParent.ToString());
                server._received.AddRange(body.ToArray());
            }

            if (answer.Length > 0)
            {
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(answer);
            }
        });
        await app.StartAsync();
        return server;
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}

/// <summary>Spec 006 FR-023 to FR-025.</summary>
[Collection(nameof(TracingAlone))]
public sealed class TracingTests(PostgresContainer db) : IClassFixture<PostgresContainer>
{
    private const string Secret = "sekret-7f3a91";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private async Task<ShopHubApp> AppAsync(
        string endpoint, List<Activity> spans, Action<IServiceCollection>? services = null, Dictionary<string, string?>? more = null)
    {
        var env = new Dictionary<string, string?>
        {
            ["DATABASE_URL"] = await db.CreateDatabaseUrlAsync("trace_" + Guid.NewGuid().ToString("N")),
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = endpoint,
            ["OTEL_SERVICE_NAME"] = "shophub",
        };
        foreach (var (key, value) in more ?? [])
        {
            env[key] = value;
        }

        return new ShopHubApp(env, services: s =>
        {
            s.ConfigureOpenTelemetryTracerProvider(t => t.AddInMemoryExporter(spans));
            services?.Invoke(s);
        });
    }

    /// <summary>A request's span ends after its answer was sent: waits for that many.</summary>
    private static async Task<List<Activity>> FlushAsync(ShopHubApp app, List<Activity> spans, int requests)
    {
        for (var i = 0; i < 50; i++)
        {
            app.Services.GetRequiredService<TracerProvider>().ForceFlush();
            if (spans.ToArray().Count(s => IsServer(s)) >= requests)
            {
                break;
            }

            await Task.Delay(100, Ct);
        }

        return [.. spans.ToArray()];
    }

    private static async Task<HttpStatusCode> GetAsync(HttpClient client, string path, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        using var response = await client.SendAsync(request, Ct);
        return response.StatusCode;
    }

    private static bool IsServer(Activity a, string? route = null) =>
        a.Kind == ActivityKind.Server && (route is null || a.GetTagItem("http.route") as string == route);

    private static bool IsDatabase(Activity a) =>
        a.Kind == ActivityKind.Client && a.GetTagItem("db.system.name") as string == "postgresql";

    [Fact]
    public async Task ARequestIsOneTraceAndACallToAShopContinuesIt()
    {
        await using var collector = await FakeServer.StartAsync();
        await using var shop = await FakeServer.StartAsync("""{"name":"Acme","adminPasswordChanged":false}""");
        List<Activity> spans = [];
        var kube = new FakeKube();
        await using var app = await AppAsync(collector.Url.ToString(), spans, s =>
        {
            kube.Register(s);
            // The real probe, except that every shop's name leads to the fake shop.
            var fake = s.Last(d => d.ServiceType == typeof(IShopAdminProbe));
            s.Remove(fake);
            s.AddHttpClient<IShopAdminProbe, HttpShopAdminProbe>((http, sp) =>
                    new HttpShopAdminProbe(http, "shops", sp.GetRequiredService<ILogger<HttpShopAdminProbe>>()))
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                {
                    ConnectCallback = async (_, ct) =>
                    {
                        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                        await socket.ConnectAsync(IPAddress.Loopback, shop.Url.Port, ct);
                        return new NetworkStream(socket, ownsSocket: true);
                    },
                });
        });

        using var owner = await Owners.SignedInAsync(app, Secret + "@example.test");
        var id = (string)(await Owners.CreateShopAsync(owner, Secret + "-name"))["id"]!;
        kube.SetReady(id);
        kube.SetAdminPassword(id, Secret + "-given");
        using (var given = await owner.SendAsync(HttpMethod.Post, $"/api/shops/{id}/admin-password"))
        {
            Assert.Equal(HttpStatusCode.OK, given.StatusCode);
        }

        // A real database error: its text is in the app's own events, but must not leave it.
        await using (var cmd = app.Services.GetRequiredService<Npgsql.NpgsqlDataSource>().CreateCommand("ALTER TABLE owners RENAME TO owners_gone"))
        {
            await cmd.ExecuteNonQueryAsync(Ct);
        }

        using (var broken = await owner.SendAsync(HttpMethod.Post, "/api/register", new { email = Secret + "-2@example.test", password = Owners.Password }))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, broken.StatusCode);
        }

        using var client = app.CreateClient();
        (string, string)[] headers =
        [
            ("Authorization", "Bearer " + Secret + "-auth"), ("User-Agent", Secret + "-agent"), ("Cookie", "x=" + Secret + "-cookie"),
            ("X-Other", Secret + "-header"), ("traceparent", "00-" + new string('a', 32) + "-" + new string('b', 16) + "-01"),
            ("tracestate", "x=" + Secret + "-state"), ("baggage", "x=" + Secret + "-baggage"), ("Host", Secret + "-host.localhost"),
        ];
        Assert.Equal(HttpStatusCode.OK, await GetAsync(client, $"/api/session?q={Secret}-query", headers));
        Assert.Equal(HttpStatusCode.NotFound, await GetAsync(client, $"/api/{Secret}-path", headers));
        Assert.Equal(HttpStatusCode.Unauthorized, await GetAsync(client, $"/api/shops/{Secret}-id", headers));

        var all = await FlushAsync(app, spans, 9);
        foreach (var route in new[] { "/api/register", "/api/signin", "/api/shops/{id}/admin-password" })
        {
            var servers = all.Where(s => IsServer(s, route)).ToList();
            Assert.True(servers.Count > 0, "no trace of " + route + ": " + string.Join(", ", all.Select(s => s.DisplayName)));
            Assert.Contains(servers, s => all.Any(d => IsDatabase(d) && d.TraceId == s.TraceId));
        }

        var request = all.Single(s => IsServer(s, "/api/shops/{id}/admin-password"));
        Assert.Equal(id, request.GetTagItem("shop"));
        Assert.Equal(200, request.GetTagItem("http.response.status_code"));
        var call = all.Single(s => s.Kind == ActivityKind.Client && s.GetTagItem("http.request.method") is not null);
        Assert.Equal(request.TraceId, call.TraceId);
        Assert.Equal($"{id}.shops.svc.cluster.local", call.GetTagItem("server.address"));
        // The shop is told the trace and which step called it.
        var parent = Assert.Single(shop.Parents);
        Assert.StartsWith($"00-{request.TraceId}-{call.SpanId}-", parent, StringComparison.Ordinal);
        Assert.Equal(1, int.Parse(parent[^2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture) & 1);

        // Nothing but requests starts a trace: not the start, not the reconciler.
        var requests = all.Where(s => IsServer(s)).Select(s => s.TraceId).ToHashSet();
        Assert.All(all, s => Assert.Contains(s.TraceId, requests));
        Assert.Contains(all, s => s.Events.Any(e => e.Name == "exception"));
        Assert.Contains(all, s => IsDatabase(s) && s.Status == ActivityStatusCode.Error);
        Assert.All(all, s => Assert.Null(s.StatusDescription));
        Assert.DoesNotContain(all, s => s.TraceId.ToString() == new string('a', 32) && s.TraceStateString is not null);

        var sent = collector.Text;
        Assert.All(collector.Requests, r => Assert.Equal("/v1/traces application/x-protobuf", r));
        foreach (var control in new[] { "POST /api/shops/{id}/admin-password", "service.name", "shophub", "postgresql", id })
        {
            Assert.Contains(control, sent, StringComparison.Ordinal);
        }

        foreach (var leak in new[]
                 {
                     Secret, Owners.Password, db.Password, "exception", "does not exist", "42P01:",
                     owner.Cookie("shophub.session")!.Split('=')[1], owner.Cookie("XSRF-TOKEN")!.Split('=')[1],
                 })
        {
            Assert.DoesNotContain(leak, sent, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task HealthAndMetricsAreNotTraced()
    {
        List<Activity> spans = [];
        var (publicPort, metricsPort) = (FreePort(), FreePort());
        await using var app = await AppAsync("http://127.0.0.1:1", spans, more: new()
        {
            ["HTTP_PORTS"] = publicPort.ToString(CultureInfo.InvariantCulture),
            ["METRICS_PORT"] = metricsPort.ToString(CultureInfo.InvariantCulture),
        });
        app.UseKestrel();
        app.StartServer();
        using var pub = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{publicPort}") };
        using var metrics = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{metricsPort}") };

        Assert.Equal(HttpStatusCode.OK, await GetAsync(pub, "/healthz"));
        Assert.Equal(HttpStatusCode.OK, await GetAsync(metrics, "/metrics"));
        Assert.Equal(HttpStatusCode.NotFound, await GetAsync(metrics, "/api/session"));
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);
        Assert.Empty(await FlushAsync(app, spans, 0));

        Assert.Equal(HttpStatusCode.OK, await GetAsync(pub, "/api/session"));
        Assert.Single(await FlushAsync(app, spans, 1), s => IsServer(s));
    }

    [Theory]
    [InlineData("01")]
    [InlineData("00")]
    public async Task AClientCantChooseATrace(string flags)
    {
        List<Activity> spans = [];
        await using var app = await AppAsync("http://127.0.0.1:1", spans);
        using var client = app.CreateClient();
        var (outside, parent) = (new string('d', 32), new string('e', 16));

        await GetAsync(client, "/api/session", ("traceparent", $"00-{outside}-{parent}-{flags}"), ("X-Forwarded-For", "203.0.113.7"));

        var request = Assert.Single(await FlushAsync(app, spans, 1), s => IsServer(s));
        Assert.NotEqual(outside, request.TraceId.ToString());
        Assert.Equal(default, request.ParentSpanId);
    }

    /// <summary>FR-022: no collector, or one that never answers, costs a request nothing.</summary>
    [Fact]
    public async Task AnUnreachableCollectorDoesNotSlowRequests()
    {
        async Task<TimeSpan> TimeAsync(string endpoint)
        {
            await using var app = await AppAsync(endpoint, []);
            using var client = app.CreateClient();
            await GetAsync(client, "/api/session");
            var started = Stopwatch.GetTimestamp();
            for (var i = 0; i < 300; i++)
            {
                Assert.Equal(HttpStatusCode.OK, await GetAsync(client, "/api/session"));
            }

            return Stopwatch.GetElapsedTime(started);
        }

        using var hangs = new TcpListener(IPAddress.Loopback, 0); // accepts, never answers
        hangs.Start();
        var off = await TimeAsync("");
        var refused = await TimeAsync("http://127.0.0.1:1");
        var hanging = await TimeAsync($"http://127.0.0.1:{((IPEndPoint)hangs.LocalEndpoint).Port}");

        // A request that waited for the collector even once would take its timeout, 5 s.
        Assert.True(refused - off < TimeSpan.FromSeconds(3), $"off {off}, refused {refused}");
        Assert.True(hanging - off < TimeSpan.FromSeconds(3), $"off {off}, hanging {hanging}");
        Assert.True(hangs.Pending(), "control: nothing was sent to the hanging collector");
    }

    [Fact]
    public async Task WithoutAnEndpointNothingIsTraced()
    {
        await using var app = await AppAsync("", []);
        using var client = app.CreateClient();
        Assert.Equal(HttpStatusCode.OK, await GetAsync(client, "/api/session"));
        Assert.Null(app.Services.GetService<TracerProvider>());
    }

    /// <summary>FR-024: the console really uses the line format, and entries of a request see its trace.</summary>
    [Fact]
    public async Task TheConsoleUsesTheLineFormatAndEntriesOfARequestSeeItsTrace()
    {
        List<Activity> spans = [];
        var seen = new TraceSink();
        await using var app = await AppAsync("http://127.0.0.1:1", spans, s => s.AddSingleton<ILoggerProvider>(seen));
        using var client = app.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, await GetAsync(client, "/api/shops"));

        Assert.Equal("line", app.Services.GetRequiredService<IOptionsMonitor<ConsoleLoggerOptions>>().CurrentValue.FormatterName);
        Assert.Contains(app.Services.GetServices<ConsoleFormatter>(), f => f is LineConsoleFormatter { Name: "line" });
        var request = (await FlushAsync(app, spans, 1)).Single(s => IsServer(s));
        Assert.Contains(request.TraceId.ToString(), seen.Traces);
    }

    private sealed class TraceSink : ILoggerProvider, ILogger
    {
        public HashSet<string> Traces { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (Activity.Current is { Recorded: true } a)
            {
                lock (Traces)
                {
                    Traces.Add(a.TraceId.ToString());
                }
            }
        }

        public void Dispose()
        {
        }
    }
}

[Collection(nameof(TracingAlone))]
public sealed class LineConsoleTests
{
    private static string Write(string message, Exception? exception = null)
    {
        using var writer = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        new LineConsoleFormatter().Write(
            new LogEntry<string>(LogLevel.Warning, "ShopHub.Api.X", new EventId(7), message, exception, (s, _) => s), null, writer);
        return writer.ToString();
    }

    [Fact]
    public void AnEntryIsOneLineWithTheTraceIdOfItsRequest()
    {
        Assert.Equal("warn: ShopHub.Api.X[7] hello\n", Write("hello"));
        Assert.Equal("warn: ShopHub.Api.X[7] a\\r\\nfail: forged System.InvalidOperationException: b\\nc\n",
            Write("a\r\nfail: forged", new InvalidOperationException("b\nc")));
        using (var untraced = new Activity("x").Start())
        {
            Assert.Equal("warn: ShopHub.Api.X[7] hello\n", Write("hello"));
        }

        using var traced = new Activity("x") { ActivityTraceFlags = ActivityTraceFlags.Recorded }.Start();
        Assert.Equal($"warn: ShopHub.Api.X[7] hello trace={traced.TraceId}\n", Write("hello"));
    }
}
