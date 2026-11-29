using System.Diagnostics;
using System.Globalization;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Prometheus;

namespace ShopHub.Api.Observability;

/// <summary>ShopHub's metrics (spec 006 contracts/monitoring.md): the duration of requests.</summary>
public sealed class HubMetrics
{
    /// <summary>Methods that get their own label value. Anything else is "OTHER": the label must stay
    /// bounded, whatever a client sends.</summary>
    private static readonly HashSet<string> KnownMethods = ["GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", "OPTIONS"];

    private readonly CollectorRegistry _registry = Metrics.NewCustomRegistry();
    private readonly Histogram _requests;

    public HubMetrics() =>
        _requests = Metrics.WithCustomRegistry(_registry).CreateHistogram(
            "http_request_duration_seconds", "Duration of HTTP requests of this copy.",
            new HistogramConfiguration
            {
                LabelNames = ["method", "code", "endpoint"],
                Buckets = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10],
            });

    /// <summary>The metrics in Prometheus' text format.</summary>
    public Task WriteAsync(Stream to, CancellationToken ct) => _registry.CollectAndExportAsTextAsync(to, ct);

    /// <summary>The route's template is the label, never the path: paths hold shop names and are unbounded.</summary>
    internal async Task ObserveAsync(HttpContext context, RequestDelegate next)
    {
        var started = Stopwatch.GetTimestamp();
        var method = KnownMethods.Contains(context.Request.Method) ? context.Request.Method : "OTHER";
        try
        {
            await next(context);
        }
        finally
        {
            var endpoint = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "";
            _requests.WithLabels(method, context.Response.StatusCode.ToString(CultureInfo.InvariantCulture), endpoint)
                .Observe(Stopwatch.GetElapsedTime(started).TotalSeconds);
        }
    }
}

/// <summary>
/// The metrics' own listener (<c>METRICS_PORT</c>, spec 006 FR-006), as in shop: it serves
/// <c>GET /metrics</c> and nothing else, and no other listener serves it. The chart's NetworkPolicy
/// admits the port only from Prometheus.
/// </summary>
public static class MetricsListener
{
    /// <summary>Connection item set by the metrics listener; nothing else can set it.</summary>
    private const string ConnectionMark = "shophub.metrics";

    /// <summary>Without a metrics port Kestrel's defaults apply.</summary>
    public static void ConfigureListeners(KestrelServerOptions options)
    {
        var settings = options.ApplicationServices.GetRequiredService<Settings>();
        if (settings.MetricsPort is not { } port)
        {
            return;
        }

        options.ListenAnyIP(settings.PublicPort);
        options.ListenAnyIP(port, listen => listen.Use(next => connection =>
        {
            connection.Items[ConnectionMark] = true;
            return next(connection);
        }));
    }

    private static bool IsMetricsConnection(HttpContext context) =>
        context.Features.Get<IConnectionItemsFeature>()?.Items.ContainsKey(ConnectionMark) == true;

    public static IApplicationBuilder UseHubMetrics(this IApplicationBuilder app)
    {
        var metrics = app.ApplicationServices.GetRequiredService<HubMetrics>();
        return app.Use(async (context, next) =>
        {
            if (!IsMetricsConnection(context))
            {
                if (context.Request.Path.StartsWithSegments("/metrics"))
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }

                await metrics.ObserveAsync(context, next);
                return;
            }

            if (context.Request.Path != "/metrics" || !HttpMethods.IsGet(context.Request.Method))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            context.Response.ContentType = "text/plain; version=0.0.4; charset=utf-8";
            await metrics.WriteAsync(context.Response.Body, context.RequestAborted);
        });
    }
}
