using System.Text.Json;
using System.Text.Json.Nodes;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Debugger;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Execution;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Meshmakers.Octo.Sdk.Common.Services;

namespace Meshmakers.Octo.Sdk.Common.EtlDataPipeline;

/// <summary>
/// Implements an extract-transform-load data orchestrator
/// </summary>
public class EtlDataOrchestrator : IEtlDataOrchestrator
{
    private readonly IServiceProvider _globalServiceProvider;
    private readonly INodeLookupService _nodeLookupService;

    /// <summary>
    /// Creates a new instance of <see cref="EtlDataOrchestrator"/>
    /// </summary>
    /// <param name="globalServiceProvider"></param>
    /// <param name="nodeLookupService"></param>
    public EtlDataOrchestrator(IServiceProvider globalServiceProvider, INodeLookupService nodeLookupService)
    {
        _globalServiceProvider = globalServiceProvider;
        _nodeLookupService = nodeLookupService;
    }

    /// <inheritdoc />
    public async Task<object?> ExecutePipelineAsync<TEtlContext>(NodeDefinitionRoot nodeDefinitionRoot,
        TEtlContext etlContext, IPipelineDebugger? pipelineDebugger = null, object? value = null,
        IPipelineExecutionMode? executionMode = null)
        where TEtlContext : class, IEtlContext
    {
        var logger = pipelineDebugger?.Logger ?? _globalServiceProvider.GetRequiredService<IPipelineLogger>();

        // Create a new scope per execution;
        // we can't dispose the scope here, because some nodes will create their sub pipeline, which will outlive this scope.
        var scope = _globalServiceProvider.CreateScope();
        var serviceProvider = scope.ServiceProvider;

        // AB#4924 increment 3 — enter the tenant of THIS execution.
        //
        // This is the single chokepoint every pipeline execution passes through, which is why the
        // tenant is entered here and nowhere else. The services around the node layer (HTTP route
        // prefixing, service-account token acquisition, the CK model cache) used to read a
        // process-wide AdapterOptions.TenantId; that property is gone, and this is what they read
        // instead.
        //
        // On a dedicated adapter etlContext.TenantId equals the adapter's own tenant on every
        // execution, so this changes no behaviour — but it makes the per-execution path the ONLY
        // path, and the whole fleet exercises it for a release before any lease exists. When
        // leasing arrives, only the value differs between consecutive executions; this site does
        // not change at all.
        //
        // Deliberately NOT disposed with the scope: the comment above explains that sub-pipelines
        // outlive this scope, and the tenant must stay in scope for them. The AsyncLocal is
        // restored when this method's async context ends, and a sub-pipeline that enters its own
        // execution restores the outer tenant on the way out.
        // 🔴 GetRequiredService, not GetService (AB#4924 increment 6). Increment 3 tolerated a
        // missing registration so adapter hosts that do not build on AdapterBuilder kept working
        // unchanged while the refactor baked. That tolerance has to go before the first lease: on a
        // pool member a missing scope means every execution silently runs with no tenant entered,
        // which is a confusing null at best and another tenant's data at worst. The registration
        // moved into AddDataPipeline() — the same call that registers this orchestrator — so every
        // host that can resolve an IEtlDataOrchestrator can resolve the scope too.
        var tenantScope = serviceProvider.GetRequiredService<IAdapterTenantScope>();
        using var tenantLease = !string.IsNullOrWhiteSpace(etlContext.TenantId)
            ? tenantScope.BeginExecution(etlContext.TenantId)
            : null;
        var contextAccessor = serviceProvider.GetRequiredService<IEtlContextAccessor<TEtlContext>>();
        contextAccessor.EtlContextFactory = () => etlContext;

        // Names this execution as the caller of the runtime-entity reads its nodes make, so the engine can report
        // an unbounded read once per execution and node (AB#9824). Describes the caller only; no read changes.
        using var runtimeReadExecution = RuntimeReadScope.BeginExecution(CreateRuntimeReadExecution(etlContext));

        // Owns the JsonDocument when CreateDataContextFromValue parsed one; the `using`
        // releases the document's pooled buffers at scope exit. Get<JsonNode>("$") below
        // returns a tree independent of the document (either a fresh Parse from raw text
        // or the overlay's _lifted JsonNode), so disposal after the return value is
        // computed is safe.
        using var dataContext = CreateDataContextFromValue(value);

        // Per-execution scratch space for large binary artifacts. Execution-scoped:
        // handles are only valid within this execution; nodes must persist/stream any
        // result before returning. Disposed (its temp directory deleted) when this
        // method exits, on both the success and the exception path.
        await using var scratchSpace = new PipelineScratchSpace();

        var rootNodeContext = NodeContext.CreateRootNodeContext(serviceProvider, logger, dataContext, pipelineDebugger,
            executionMode, scratchSpace);

        pipelineDebugger?.BeginPipelineExecution();

        if (nodeDefinitionRoot.Transformations == null)
        {
            rootNodeContext.Warning("No transformations found in the pipeline configuration");
            return null;
        }

        // This is the last delegate in the sequence -> it will call the next node in the pipeline
        NodeDelegate nextDelegate = (ds, nc) =>
        {
            nc.Unregister(ds);

            // Mirror only when we ran in a sub-context. When ds is the outer
            // dataContext (no sub-context layer), Set("$", Get<JsonNode>("$"))
            // would lift the entire base document into the overlay and defeat
            // every HasWrites fast path. See migration spec §5.1.
            if (!ReferenceEquals(ds, dataContext))
            {
                dataContext.Set("$", ds.Get<JsonNode>("$"));
            }
            return Task.CompletedTask;
        };

        try
        {
            rootNodeContext.Info("Executing pipeline");

            foreach (var deprecatedNode in NodeDeprecationInspector.FindDeprecatedNodes(nodeDefinitionRoot))
            {
                rootNodeContext.Warning("Pipeline uses deprecated node {NodeQualifiedName}. {DeprecationMessage}",
                    deprecatedNode.QualifiedName, deprecatedNode.Message ?? string.Empty);
            }

            uint sequenceNumber = 0;
            foreach (var nodeConfiguration in nodeDefinitionRoot.Transformations.Reverse())
            {
                if (!_nodeLookupService.TryGetNodeConfigurationQualifiedName(nodeConfiguration.GetType(),
                        out var nodeQualifiedName))
                {
                    throw DataPipelineException.UnknownConfigurationType(nodeConfiguration.GetType());
                }

                if (!_nodeLookupService.TryCreateInstance(serviceProvider, nodeQualifiedName!, nextDelegate,
                        out var node))
                {
                    throw DataPipelineException.UnknownObjectPipelineNode(nodeQualifiedName!);
                }


                // This is the next delegate in the sequence -> it will call the next node in the sequence
                nextDelegate = async (ds, nc) =>
                {
                    if (nc != rootNodeContext)
                    {
                        nc.Unregister(ds);
                    }

                    var nodeContext = rootNodeContext.RegisterChildNode(nodeQualifiedName!, sequenceNumber++,
                        nodeConfiguration, ds);
                    nodeContext.Debug("Forward Executing");
                    try
                    {
                        using (RuntimeReadNodeScope.Begin(nodeQualifiedName!, nodeContext))
                        {
                            await node!.ProcessObjectAsync(ds, nodeContext);
                        }
                    }
                    catch (DataPipelineException e)
                    {
                        // AB#5538: the message travels to the execution log and to the error message
                        // persisted on the pipeline execution - mask values registered as secret.
                        var redacted = nodeContext.SecretRegistry?.RedactException(e) ?? e;
                        if (ReferenceEquals(redacted, e))
                        {
                            throw;
                        }

                        throw redacted;
                    }
                    catch (Exception e)
                    {
                        nodeContext.Error(e, "Error executing node");
                        throw DataPipelineException.NodeExecutionFailed(nodeContext.NodePath,
                            nodeContext.SecretRegistry?.RedactException(e) ?? e);
                    }

                    nodeContext.Debug("Reverse completed");
                };
            }

            await nextDelegate(dataContext, rootNodeContext);
            rootNodeContext.Unregister(dataContext);
            rootNodeContext.Info("Pipeline completed");
        }
        catch (PipelineFailedOnPurposeException failedOnPurpose)
        {
            var redacted = (PipelineFailedOnPurposeException)rootNodeContext.SecretRegistry.RedactException(
                failedOnPurpose);
            rootNodeContext.Warning("Pipeline ended as failed by node {FailNodePath}: {FailMessage}",
                redacted.NodePath, redacted.Message);
            if (ReferenceEquals(redacted, failedOnPurpose))
            {
                throw;
            }

            throw redacted;
        }
        catch (Exception e)
        {
            rootNodeContext.Error(e, "Error during pipeline execution");
            var redacted = rootNodeContext.SecretRegistry.RedactException(e);
            if (ReferenceEquals(redacted, e))
            {
                throw;
            }

            throw redacted;
        }
        finally
        {
            // AB#9006: per-record conditions (e.g. a missing ExecuteCSharp argument path) are
            // reported once per execution with their count — on success and on failure, and
            // before the debugger ends so the debug panel shows them too.
            rootNodeContext.LogAggregator.Flush(rootNodeContext);

            try
            {
                // end debugging
                if (pipelineDebugger != null)
                {
                    await pipelineDebugger.EndPipelineExecutionAsync();
                }
            }
            catch (Exception e)
            {
                rootNodeContext.Error(e, "Error during sending debug information");
            }
        }

        return dataContext.Get<JsonNode>("$");
    }

    /// <summary>
    /// Describes the execution for <see cref="RuntimeReadScope" />. Observability only: a context that cannot name
    /// one of its ids (e.g. a hand-built test context) leaves that id out instead of failing the execution.
    /// </summary>
    private static RuntimeReadExecution CreateRuntimeReadExecution(IEtlContext etlContext)
    {
        return new RuntimeReadExecution(
            TryFormat(() => etlContext.TenantId),
            TryFormat(() => etlContext.PipelineRtEntityId.RtId.ToString()),
            null,
            TryFormat(() => etlContext.DataFlowRtId.ToString()),
            TryFormat(() => etlContext.PipelineExecutionId.ToString()));

        static string? TryFormat(Func<string?> read)
        {
            try
            {
                var value = read();
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    private static DataContextImpl CreateDataContextFromValue(object? value)
    {
        if (value is null)
        {
            return new DataContextImpl();
        }

        if (value is JsonNode node)
        {
            var json = node.ToJsonString(SystemTextJsonOptions.Default);
            return new DataContextImpl(JsonDocument.Parse(json));
        }

        if (value is JsonDocument doc)
        {
            return new DataContextImpl(doc);
        }

        if (value is JsonElement element)
        {
            return new DataContextImpl(element);
        }

        // Fall back to serializing arbitrary CLR objects.
        var serialized = JsonSerializer.SerializeToUtf8Bytes(value, SystemTextJsonOptions.Default);
        return new DataContextImpl(JsonDocument.Parse(serialized));
    }
}
