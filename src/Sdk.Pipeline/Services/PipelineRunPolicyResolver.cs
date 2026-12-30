using System.Reflection;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Configuration;

namespace Meshmakers.Octo.Sdk.Common.Services;

/// <summary>
///     The concurrency rule of a trigger that does not carry the <c>concurrency</c> setting. The one place to change when
///     a kind of trigger is to be protected without the setting.
/// </summary>
public interface IPipelineRunDefaultPolicy
{
    /// <summary>
    ///     The rule for <paramref name="trigger" />.
    /// </summary>
    PipelineRunPolicy GetPolicy(ITriggerNodeConfiguration trigger);
}

/// <summary>
///     The protection is opt-in: without the setting every run starts. That scheduled runs are latest-only comes from the
///     consumer of their queue, not from here.
/// </summary>
internal sealed class OptInPipelineRunDefaultPolicy : IPipelineRunDefaultPolicy
{
    public PipelineRunPolicy GetPolicy(ITriggerNodeConfiguration trigger)
    {
        return PipelineRunPolicy.Parallel;
    }
}

/// <summary>
///     Turns the settings of a trigger into its concurrency rule and refuses settings that make no sense.
/// </summary>
/// <param name="defaultPolicy">The rule of a trigger without the setting</param>
public sealed class PipelineRunPolicyResolver(IPipelineRunDefaultPolicy defaultPolicy)
{
    /// <summary>
    ///     The message of the deployment error starts with this code when the trigger does not support the setting.
    /// </summary>
    public const string NotSupportedErrorCode = "PIPELINE_CONCURRENCY_NOT_SUPPORTED";

    /// <summary>
    ///     Default and upper bound of the longest wait. HTTP: an ingress ends a request after 60 seconds. Manual: the
    ///     controller waits 30 seconds for the answer. Everything else: wait and run together have to stay below the 30
    ///     minutes after which the broker takes an unacknowledged event back.
    /// </summary>
    private static (TimeSpan Default, TimeSpan Maximum) GetWaitBounds(PipelineRunStartKind kind)
    {
        return kind switch
        {
            PipelineRunStartKind.HttpRequest => (TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30)),
            PipelineRunStartKind.Manual => (TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20)),
            _ => (TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20))
        };
    }

    /// <summary>
    ///     The rule of <paramref name="trigger" />.
    /// </summary>
    /// <exception cref="PipelineExecutionException">The settings contradict each other or are out of range</exception>
    public PipelineRunPolicy Resolve(ITriggerNodeConfiguration trigger)
    {
        ArgumentNullException.ThrowIfNull(trigger);

        if ((trigger as TriggerNodeConfiguration)?.Concurrency is not { } concurrency)
        {
            return defaultPolicy.GetPolicy(trigger);
        }

        if (trigger.GetType().GetCustomAttribute<NodeConcurrencyNotSupportedAttribute>() is { } notSupported)
        {
            throw new PipelineExecutionException(
                $"{NotSupportedErrorCode}: Trigger '{GetName(trigger)}' does not support 'concurrency' yet, {notSupported.Reason}. Remove the setting.");
        }

        var kind = trigger.GetType().GetCustomAttribute<NodeRunStartKindAttribute>()?.Kind ?? PipelineRunStartKind.Event;
        if (trigger is IAllowConcurrentExecutionConfiguration { AllowConcurrentExecution: true })
        {
            throw Invalid(trigger, "'concurrency' and 'allowConcurrentExecution' contradict each other, remove one of them");
        }

        if (concurrency.Group != null && string.IsNullOrWhiteSpace(concurrency.Group))
        {
            throw Invalid(trigger, "'concurrency.group' is empty; name a group, or remove it to cover the pipeline itself");
        }

        var mode = concurrency.WhenBusy switch
        {
            PipelineRunBusyBehavior.Reject => PipelineRunMode.Reject,
            PipelineRunBusyBehavior.Wait => PipelineRunMode.Wait,
            PipelineRunBusyBehavior.Coalesce => PipelineRunMode.Coalesce,
            _ => throw Invalid(trigger, "'concurrency.whenBusy' is required, allowed are Reject, Wait and Coalesce")
        };

        if (mode == PipelineRunMode.Coalesce && kind != PipelineRunStartKind.Scheduled)
        {
            throw Invalid(trigger,
                "'Coalesce' as 'concurrency.whenBusy' is only possible on a scheduled trigger, because the input of a start would be lost; use Wait or Reject");
        }

        return new PipelineRunPolicy(mode, concurrency.Group?.Trim(), GetMaxWait(trigger, concurrency, mode, kind));
    }

    private static TimeSpan GetMaxWait(ITriggerNodeConfiguration trigger, TriggerConcurrencyConfiguration concurrency,
        PipelineRunMode mode, PipelineRunStartKind kind)
    {
        if (mode != PipelineRunMode.Wait)
        {
            return concurrency.MaxWait == null
                ? TimeSpan.Zero
                : throw Invalid(trigger, "'concurrency.maxWait' is only possible with 'Wait' as 'concurrency.whenBusy'");
        }

        var (defaultWait, maximum) = GetWaitBounds(kind);
        var maxWait = concurrency.MaxWait ?? defaultWait;
        if (maxWait <= TimeSpan.Zero || maxWait > maximum)
        {
            throw Invalid(trigger,
                $"'concurrency.maxWait' is {maxWait:c}, allowed on this trigger is more than zero and at most {maximum:c}");
        }

        return maxWait;
    }

    // The controller masks every line of the pipeline definition that a message repeats: do not write a setting as
    // 'key: value', or the word that helps the author is gone.
    private static PipelineExecutionException Invalid(ITriggerNodeConfiguration trigger, string reason)
    {
        return new PipelineExecutionException($"Trigger '{GetName(trigger)}': {reason}.");
    }

    private static string GetName(ITriggerNodeConfiguration trigger)
    {
        var name = trigger.GetType().GetCustomAttribute<NodeNameAttribute>();
        return name == null ? trigger.GetType().Name : $"{name.Name}@{name.Version}";
    }
}
