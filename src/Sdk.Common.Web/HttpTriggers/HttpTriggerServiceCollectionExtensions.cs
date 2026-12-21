using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.DependencyInjection;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meshmakers.Octo.Sdk.Common.Web.HttpTriggers;

/// <summary>
///     Registers the HTTP trigger <c>FromHttpRequest@2</c> in an ASP.NET Core adapter host (for example one started
///     with <see cref="Sockets.WebAdapterBuilder" />).
/// </summary>
public static class HttpTriggerServiceCollectionExtensions
{
    /// <summary>
    ///     Registers the node <c>FromHttpRequest@2</c> and the route table. The caller check, the audit and the dry run
    ///     are added with <c>TryAdd</c>: a host that registers its own <see cref="IHttpRouteCallerCheck" />,
    ///     <see cref="IHttpRouteAudit" />, <see cref="IHttpTriggerDryRunEndpoints" /> or
    ///     <see cref="IHttpRouteErrorMapper" /> before this call keeps it. The defaults are
    ///     <see cref="SiteTokenCallerCheck" /> (every route is refused while no site token is configured),
    ///     <see cref="LogOnlyHttpRouteAudit" /> and no dry run.
    /// </summary>
    public static IDataPipelineBuilder AddHttpRequestTrigger(this IDataPipelineBuilder builder)
    {
        builder.Services.AddOptions<HttpTriggerOptions>().BindConfiguration(HttpTriggerOptions.SectionName);
        builder.Services.TryAddSingleton<IHttpRouteCallerCheck, SiteTokenCallerCheck>();
        builder.Services.TryAddSingleton<IHttpRouteAudit, LogOnlyHttpRouteAudit>();
        builder.Services.TryAddSingleton<IHttpTriggerDryRunEndpoints, NoHttpTriggerDryRunEndpoints>();
        builder.Services.TryAddSingleton<IHttpRouteErrorMapper, NoHttpRouteErrorMapper>();
        builder.Services.TryAddSingleton<IHttpRouteService, HttpRouteService>();
        builder.RegisterTriggerNode<FromHttpRequestNode2>();
        return builder;
    }

    /// <summary>
    ///     Answers requests on the published routes; a request on no route goes to the next middleware. Call it after
    ///     the authentication middleware when the host's caller check reads the authenticated user.
    /// </summary>
    public static IApplicationBuilder UseHttpRequestTriggers(this IApplicationBuilder app)
    {
        return app.UseMiddleware<DynamicRouteMiddleware>();
    }
}
