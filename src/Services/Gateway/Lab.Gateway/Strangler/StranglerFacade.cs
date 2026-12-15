namespace Lab.Gateway.Strangler;

/// <summary>
/// The Strangler Fig facade. It runs before routing, matches the request against the seams, picks the side that answers and marks
/// the request with an internal header that the YARP routes strangler-legacy and strangler-modern match on. A client can never pick
/// the side itself, because the header is stripped from every incoming request first. Safe reads that the stage shadows are copied
/// to the other side and compared after the client has its answer.
/// </summary>
public sealed class StranglerFacade(RequestDelegate next, StranglerPlans plans, ShadowTraffic shadow)
{
    public const string TargetHeader = "X-Strangler-Target";

    public async Task InvokeAsync(HttpContext context)
    {
        context.Request.Headers.Remove(TargetHeader);
        context.Request.Headers.Remove(ShadowTraffic.ShadowHeader);
        var plan = plans.Current;
        if (!plan.TryMatch(context.Request.Method, context.Request.Path, out var seam, out var route))
        {
            await next(context);
            return;
        }

        var method = context.Request.Method;
        var safe = HttpMethods.IsGet(method) || HttpMethods.IsHead(method);
        var tenant = context.Request.Headers[plan.TenantHeader].FirstOrDefault();
        var decision = StranglerRouter.Decide(seam, tenant, safe);
        context.Request.Headers[TargetHeader] = decision.Primary == Target.Modern ? "modern" : "legacy";
        StranglerMetrics.Route(seam, decision.Primary);
        if (!decision.Shadow)
        {
            await next(context);
            return;
        }

        var other = decision.Primary == Target.Legacy ? plan.ModernCluster : plan.LegacyCluster;
        var shadowCall = shadow.SendAsync(ShadowTraffic.Snapshot(context.Request), other, plan);
        var original = context.Response.Body;
        await using var tee = new TeeStream(original, plan.MaxCompareBytes);
        context.Response.Body = tee;
        try
        {
            await next(context);
        }
        finally
        {
            context.Response.Body = original;
        }

        var primary = new CapturedResponse(context.Response.StatusCode, tee.Captured.ToArray(), tee.TooLarge);
        _ = shadow.CompareAsync(seam, route, decision.Primary, primary, shadowCall);
    }
}
