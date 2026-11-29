using System.Net;
using System.Net.Sockets;

namespace ShopHub.Api.Tests.Integration.Postgres;

/// <summary>Spec 006 FR-006: metrics on their own listener (Kestrel, real ports) and nowhere else.</summary>
public sealed class MetricsTests(PostgresContainer db) : IClassFixture<PostgresContainer>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private async Task<(ShopHubApp App, HttpClient Public)> StartAsync(int metricsPort)
    {
        var publicPort = FreePort();
        var app = new ShopHubApp(new Dictionary<string, string?>
        {
            ["DATABASE_URL"] = await db.CreateDatabaseUrlAsync("app_" + Guid.NewGuid().ToString("N")),
            ["HTTP_PORTS"] = publicPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["METRICS_PORT"] = metricsPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
        });
        if (metricsPort == 0)
        {
            app.UseKestrel(publicPort);
        }
        else
        {
            app.UseKestrel(); // with a port, the test host would replace the app's own listeners
        }

        app.StartServer();
        return (app, new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{publicPort}") });
    }

    private static async Task<HttpStatusCode> StatusAsync(HttpClient client, string path, string? host = null, HttpMethod? method = null)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Host = host;
        using var response = await client.SendAsync(request, Ct);
        return response.StatusCode;
    }

    [Fact]
    public async Task MetricsAreOnlyOnTheirPortAndNameNoPath()
    {
        var port = FreePort();
        var (app, pub) = await StartAsync(port);
        await using var _app = app;
        using var _pub = pub;
        using var metrics = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

        Assert.Equal(HttpStatusCode.OK, await StatusAsync(pub, "/healthz"));
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(pub, "/api/shops/secretshop7"));
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(pub, "/api/unknown-path-7"));
        await StatusAsync(pub, "/api/unknown-path-7", method: new HttpMethod("XYZZY"));

        // The public port has no /metrics, with any spelling or a forged Host.
        foreach (var path in new[] { "/metrics", "/METRICS", "/metrics/", "/metrics/x", "/%6Detrics" })
        {
            Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(pub, path, metrics.BaseAddress.Authority));
        }

        // The metrics port has nothing else.
        foreach (var path in new[] { "/", "/api/session", "/healthz", "/index.html" })
        {
            Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(metrics, path, pub.BaseAddress!.Authority));
        }

        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(metrics, "/metrics", method: HttpMethod.Post));

        using var response = await metrics.GetAsync(new Uri("/metrics", UriKind.Relative), Ct);
        Assert.Equal("text/plain; version=0.0.4; charset=utf-8", response.Content.Headers.ContentType!.ToString());
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("method=\"GET\",code=\"200\",endpoint=\"/healthz\"", text, StringComparison.Ordinal);
        Assert.Contains("method=\"GET\",code=\"401\",endpoint=\"/api/shops/{", text, StringComparison.Ordinal);
        Assert.Contains("method=\"OTHER\"", text, StringComparison.Ordinal);
        foreach (var leak in new[] { "secretshop7", "unknown-path-7", "XYZZY" })
        {
            Assert.DoesNotContain(leak, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task WithoutAMetricsPortThereAreNoMetrics()
    {
        var (app, pub) = await StartAsync(0);
        await using var _app = app;
        using var _pub = pub;

        Assert.Equal(HttpStatusCode.OK, await StatusAsync(pub, "/healthz"));
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(pub, "/metrics"));
    }
}
