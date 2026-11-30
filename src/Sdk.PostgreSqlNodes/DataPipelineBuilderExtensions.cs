using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration.DependencyInjection;
using Meshmakers.Octo.Sdk.PostgreSqlNodes.Nodes.Loads;
using Meshmakers.Octo.Sdk.PostgreSqlNodes.Services;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Meshmakers.Octo.Sdk.PostgreSqlNodes;

/// <summary>
/// Extensions for PostgreSQL pipeline nodes
/// </summary>
public static class DataPipelineBuilderExtensions
{
    /// <summary>
    /// Adds the PostgreSQL pipeline nodes (<c>PostgreSqlWrite@1</c>)
    /// </summary>
    /// <param name="pipelineBuilder">The pipeline builder</param>
    /// <returns>The pipeline builder</returns>
    public static IDataPipelineBuilder AddPostgreSqlNodes(this IDataPipelineBuilder pipelineBuilder)
    {
        pipelineBuilder.RegisterNodeConfiguration<PostgreSqlWriteNodeConfiguration>();
        pipelineBuilder.RegisterNode<PostgreSqlWriteNode>();

        pipelineBuilder.Services.TryAddSingleton<IPostgreSqlSessionFactory, NpgsqlSessionFactory>();
        pipelineBuilder.Services.TryAddSingleton<IPostgreSqlBatchWriter, PostgreSqlBatchWriter>();

        return pipelineBuilder;
    }
}
