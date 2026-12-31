using Microsoft.Extensions.DependencyInjection.Extensions;
using Meshmakers.Common.Shared.Services;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.DependencyInjection;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.Serializer;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Debugger;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering.EdgeBuffer;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.DurableEntries;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Control;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Extracts;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Loads;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Transforms;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Transforms.Aggregations;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Triggers;
using Meshmakers.Octo.Sdk.Common.Services;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
///     Extension methods for adding Ck model compiler services to the DI container.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    ///     Adds Octo Mesh data pipeline serializer services to the specified <see cref="IServiceCollection" />.
    /// </summary>
    /// <param name="services"></param>
    // ReSharper disable once MemberCanBePrivate.Global
    public static IDataPipelineBuilder AddDataPipelineSerializer(this IServiceCollection services)
    {
        // Adding serializers
        services.AddSingleton<IPipelineConfigurationSerializer, YamlPipelineConfigurationSerializer>();
        services.AddSingleton<IJsonPipelineConfigurationSerializer, JsonPipelineConfigurationSerializer>();
        
        var pipelineBuilder = new DataPipelineBuilder(services);
        
        // Register control nodes
        pipelineBuilder.RegisterNodeConfiguration<SelectByPathNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<ForEachNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<ForNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<IfNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<SwitchNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<GroupNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<FailNodeConfiguration>();

        // Register extract nodes
        pipelineBuilder.RegisterNodeConfiguration<GetPipelineConfigByWellKnownNameNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<SetArrayOfPrimitiveValuesNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<SetJsonNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<SetPrimitiveValueNodeConfiguration>();
        
        // Register load nodes
        pipelineBuilder.RegisterNodeConfiguration<ToPipelineDataEventNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<SetPipelineExecutionResultNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<ToWebhookNodeConfiguration>();

        // Register transform nodes
        pipelineBuilder.RegisterNodeConfiguration<ConcatNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<ConvertDataTypeNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<DistinctNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<FlattenNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<GroupByNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<SortNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<TakeNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<LinearScalerNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<LoggerNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<MapNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<PrintDebugNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<ProjectNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<FormatStringNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<ExecuteCSharpNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<MathNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<DateTimeNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<JoinNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<SumAggregationNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<CountNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<Base64EncodeNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<Base64DecodeNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<TransformStringNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<HashNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<GzipNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<GunzipNodeConfiguration>();

        // Register trigger nodes
#if NET10_0_OR_GREATER
        pipelineBuilder.RegisterNodeConfiguration<FromExecutePipelineCommandNodeConfiguration>();
#endif
        pipelineBuilder.RegisterNodeConfiguration<FromPipelineDataEventNodeConfiguration>();
        pipelineBuilder.RegisterNodeConfiguration<FromPollingNodeConfiguration>();
        
        return pipelineBuilder;
    }
    
    /// <summary>
    /// Adds what keeps runs apart whose triggers carry the <c>concurrency</c> setting: one guard per process. Part of
    /// <see cref="AddDataPipeline" />.
    /// </summary>
    /// <param name="services">The service collection</param>
    /// <returns>The service collection</returns>
    public static IServiceCollection AddPipelineRunGuard(this IServiceCollection services)
    {
        services.TryAddSingleton<IPipelineRunDefaultPolicy, OptInPipelineRunDefaultPolicy>();
        services.TryAddSingleton<PipelineRunPolicyResolver>();
        services.TryAddSingleton<IPipelineRunGuard, PipelineRunGuard>();
        services.TryAddSingleton<IPipelineRunStarter, PipelineRunStarter>();
        return services;
    }

    /// <summary>
    /// Adds ETL pipeline services
    /// </summary>
    /// <returns></returns>
    public static IDataPipelineBuilder AddDataPipeline(this IServiceCollection services)
    {
        var builder = services.AddDataPipelineSerializer();

        // Add orchestrator
        services.AddTransient<IPipelineLogger, DefaultPipelineLogger>();
        services.AddTransient<IPipelineDebugSerializer, PipelineDebugSerializer>();
        services.AddTransient<ICompressionService, CompressionService>();
        services.AddTransient<IEtlDataOrchestrator, EtlDataOrchestrator>();

        // AB#4924 - the per-execution tenant the orchestrator enters. Registered HERE, next to the
        // orchestrator that requires it, rather than only in AdapterBuilder/WebAdapterBuilder:
        // increment 6 replaced the orchestrator's GetService tolerance with GetRequiredService, and
        // every host that can resolve an IEtlDataOrchestrator must therefore be able to resolve this.
        // TryAdd so a pool member (AddAdapterPoolMember) can register the lease-aware implementation
        // before this call without being overwritten by the dedicated one.
        services.TryAddSingleton<IAdapterTenantScope, AdapterTenantScope>();

        // Add services for nodes
        services.AddTransient<IPollingService, PollingService>();

        // Add buffer services (Phase 7 — restored after JsonNode-based LiteDB BSON converter)
        services.AddSingleton(typeof(IEdgeDataBuffer<>), typeof(EdgeDataBuffer<>));
        services.AddSingleton<ILiteDBFactory, LiteDbFileFactory>();
        services.AddHostedService<BufferSchedulerHostedService>();
        services.AddSingleton<IBufferScheduler, BufferScheduler>();

        // Durable entries of the adapter (one LiteDB file, opened on first use). The host binds
        // DurableEntryStoreOptions from the "DurableEntryStore" section; without it the default path applies.
        services.AddOptions<DurableEntryStoreOptions>();
        services.TryAddSingleton<IDurableEntryStore, LiteDbDurableEntryStore>();

        services.AddSingleton<IContextCreatorService, DefaultContextCreatorService>();

        services.AddPipelineRunGuard();

        // AB#5231: the send-path wake gate of ToPipelineDataEvent@1. The default asks nobody; an
        // adapter with a controller connection replaces it with the hub-backed waker.
        services.TryAddSingleton<IPipelineDataEventTargetWaker, NoPipelineDataEventTargetWaker>();

        // AB#5538: which configuration attributes are Secret; adapters with a CK model replace it.
        services.TryAddSingleton<IConfigurationSecretAttributeResolver, NoConfigurationSecretAttributeResolver>();

        // EtlContext
        services.AddScoped(typeof(IEtlContextAccessor<>), typeof(EtlContextAccessor<>));

        // Register control nodes
        builder.RegisterNode<SelectByPathNode>();
        builder.RegisterNode<ForEachNode>();
        builder.RegisterNode<ForNode>();
        builder.RegisterNode<IfNode>();
        builder.RegisterNode<SwitchNode>();
        builder.RegisterNode<GroupNode>();
        builder.RegisterNode<FailNode>();

        // Register extract nodes
        builder.RegisterNode<SetArrayOfPrimitiveValuesNode>();
        builder.RegisterNode<SetJsonNode>();
        builder.RegisterNode<SetPrimitiveValueNode>();
        builder.RegisterNode<BufferRetrievalNode>();
        builder.RegisterNode<ReadDurableEntriesNode>();
        builder.RegisterNode<GetDurableEntryNode>();

        // Register extract nodes
        builder.RegisterNode<GetPipelineConfigByWellKnownNameNode>();

        // Register load nodes
        builder.RegisterNode<BufferNode>();
        builder.RegisterNode<PutDurableEntryNode>();
        builder.RegisterNode<ConfirmDurableEntryNode>();
        builder.RegisterNode<ToPipelineDataEventNode>();
        builder.RegisterNode<SetPipelineExecutionResultNode>();
        builder.RegisterNode<ToWebhookNode>();
        services.AddHttpClient("Webhook");

        // Register transform nodes
        builder.RegisterNode<ConcatNode>();
        builder.RegisterNode<ConvertDataTypeNode>();
        builder.RegisterNode<DistinctNode>();
        builder.RegisterNode<FlattenNode>();
        builder.RegisterNode<GroupByNode>();
        builder.RegisterNode<SortNode>();
        builder.RegisterNode<TakeNode>();
        builder.RegisterNode<LinearScalerNode>();
        builder.RegisterNode<LoggerNode>();
        builder.RegisterNode<MapNode>();
        builder.RegisterNode<PrintDebugNode>();
        builder.RegisterNode<ProjectNode>();
        builder.RegisterNode<FormatStringNode>();
        builder.RegisterNode<ExecuteCSharpNode>();
        builder.RegisterNode<MathNode>();
        builder.RegisterNode<DateTimeNode>();
        builder.RegisterNode<JoinNode>();
        builder.RegisterNode<SumAggregationNode>();
        builder.RegisterNode<CountNode>();
        builder.RegisterNode<Base64EncodeNode>();
        builder.RegisterNode<Base64DecodeNode>();
        builder.RegisterNode<TransformStringNode>();
        builder.RegisterNode<HashNode>();
        builder.RegisterNode<GzipNode>();
        builder.RegisterNode<GunzipNode>();

        // Register trigger nodes
#if NET10_0_OR_GREATER
        builder.RegisterTriggerNode<FromExecutePipelineCommandNode>();
#endif
        builder.RegisterTriggerNode<FromPipelineDataEventNode>();
        builder.RegisterTriggerNode<FromPollingNode>();
        
        return builder;
    }
}