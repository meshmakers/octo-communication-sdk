#pragma warning disable CS8602 // Dereference of a possibly null reference.

using System.Text.Json;
using FakeItEasy;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Transforms;
using Meshmakers.Octo.Sdk.Common.Services;
using Microsoft.Extensions.DependencyInjection;
using Sdk.Common.Tests.Fixtures;

namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.Transforms;

public class MathNodeTests(NodeFixture fixture) : IClassFixture<NodeFixture>
{
    private (IDataContext, INodeContext) PrepareTest(MathNodeConfiguration mathNodeConfiguration)
    {
        var logger = A.Fake<IPipelineLogger>();
        var seed = new
        {
            items = new[]
            {
                new { value = 10.0, multiplier = 2.0 },
                new { value = 20.0, multiplier = 3.0 },
                new { value = 5.5, multiplier = 1.5 }
            },
            globalMultiplier = 4.0,
            singleValue = 15.0
        };
        var json = JsonSerializer.Serialize(seed, SystemTextJsonOptions.Default);
        var dataContext = new DataContextImpl(JsonDocument.Parse(json));
        var rootNodeContext = NodeContext.CreateRootNodeContext(fixture.Services.BuildServiceProvider(), logger, dataContext);
        var nodeContext = rootNodeContext.RegisterChildNode("Math", 0, mathNodeConfiguration, dataContext);
        return (dataContext, nodeContext);
    }

    private (IDataContext, INodeContext) PrepareRoundingTest(MathNodeConfiguration mathNodeConfiguration)
    {
        var logger = A.Fake<IPipelineLogger>();
        var seed = new
        {
            values = new[]
            {
                new { amount = 3.14159 },
                new { amount = 2.67891 },
                new { amount = 10.999 },
                new { amount = 123.456789 },
                new { amount = 0.12345 }
            },
            singleAmount = 15.6789
        };
        var json = JsonSerializer.Serialize(seed, SystemTextJsonOptions.Default);
        var dataContext = new DataContextImpl(JsonDocument.Parse(json));
        var rootNodeContext = NodeContext.CreateRootNodeContext(fixture.Services.BuildServiceProvider(), logger, dataContext);
        var nodeContext = rootNodeContext.RegisterChildNode("Math", 0, mathNodeConfiguration, dataContext);
        return (dataContext, nodeContext);
    }

    [Fact]
    public async Task ProcessObjectAsync_Add_WithValue_OK()
    {
        MathNodeConfiguration mathNodeConfiguration = new()
        {
            Path = "$.items[*]",
            ItemPath = "$.value",
            ItemTargetPath = "$.result",
            Operation = MathOperationDto.Add,
            Value = 5.0
        };

        var (dataContext, nodeContext) = PrepareTest(mathNodeConfiguration);
        var fn = A.Fake<NodeDelegate>();
        var testee = new MathNode(fn);

        await testee.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        Assert.Equal(15.0, dataContext.Get<double>("$.items[0].result"));
        Assert.Equal(25.0, dataContext.Get<double>("$.items[1].result"));
        Assert.Equal(10.5, dataContext.Get<double>("$.items[2].result"));
    }

    [Fact]
    public async Task ProcessObjectAsync_Subtract_WithValue_OK()
    {
        MathNodeConfiguration mathNodeConfiguration = new()
        {
            Path = "$.items[*]",
            ItemPath = "$.value",
            ItemTargetPath = "$.result",
            Operation = MathOperationDto.Subtract,
            Value = 3.0
        };

        var (dataContext, nodeContext) = PrepareTest(mathNodeConfiguration);
        var fn = A.Fake<NodeDelegate>();
        var testee = new MathNode(fn);

        await testee.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        Assert.Equal(7.0, dataContext.Get<double>("$.items[0].result"));
        Assert.Equal(17.0, dataContext.Get<double>("$.items[1].result"));
        Assert.Equal(2.5, dataContext.Get<double>("$.items[2].result"));
    }

    [Fact]
    public async Task ProcessObjectAsync_Multiply_WithValue_OK()
    {
        MathNodeConfiguration mathNodeConfiguration = new()
        {
            Path = "$.items[*]",
            ItemPath = "$.value",
            ItemTargetPath = "$.result",
            Operation = MathOperationDto.Multiply,
            Value = 2.0
        };

        var (dataContext, nodeContext) = PrepareTest(mathNodeConfiguration);
        var fn = A.Fake<NodeDelegate>();
        var testee = new MathNode(fn);

        await testee.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        Assert.Equal(20.0, dataContext.Get<double>("$.items[0].result"));
        Assert.Equal(40.0, dataContext.Get<double>("$.items[1].result"));
        Assert.Equal(11.0, dataContext.Get<double>("$.items[2].result"));
    }

    [Fact]
    public async Task ProcessObjectAsync_Divide_WithValue_OK()
    {
        MathNodeConfiguration mathNodeConfiguration = new()
        {
            Path = "$.items[*]",
            ItemPath = "$.value",
            ItemTargetPath = "$.result",
            Operation = MathOperationDto.Divide,
            Value = 2.0
        };

        var (dataContext, nodeContext) = PrepareTest(mathNodeConfiguration);
        var fn = A.Fake<NodeDelegate>();
        var testee = new MathNode(fn);

        await testee.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        Assert.Equal(5.0, dataContext.Get<double>("$.items[0].result"));
        Assert.Equal(10.0, dataContext.Get<double>("$.items[1].result"));
        Assert.Equal(2.75, dataContext.Get<double>("$.items[2].result"));
    }

    [Fact]
    public async Task ProcessObjectAsync_Add_WithValuePath_OK()
    {
        MathNodeConfiguration mathNodeConfiguration = new()
        {
            Path = "$.items[*]",
            ItemPath = "$.value",
            ItemTargetPath = "$.result",
            Operation = MathOperationDto.Add,
            ValuePath = "$.globalMultiplier"
        };

        var (dataContext, nodeContext) = PrepareTest(mathNodeConfiguration);
        var fn = A.Fake<NodeDelegate>();
        var testee = new MathNode(fn);

        await testee.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        Assert.Equal(14.0, dataContext.Get<double>("$.items[0].result"));
        Assert.Equal(24.0, dataContext.Get<double>("$.items[1].result"));
        Assert.Equal(9.5, dataContext.Get<double>("$.items[2].result"));
    }

    [Fact]
    public async Task ProcessObjectAsync_Multiply_WithValuePath_OK()
    {
        MathNodeConfiguration mathNodeConfiguration = new()
        {
            Path = "$.items[*]",
            ItemPath = "$.value",
            ItemTargetPath = "$.result",
            Operation = MathOperationDto.Multiply,
            ValuePath = "$.globalMultiplier"
        };

        var (dataContext, nodeContext) = PrepareTest(mathNodeConfiguration);
        var fn = A.Fake<NodeDelegate>();
        var testee = new MathNode(fn);

        await testee.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        Assert.Equal(40.0, dataContext.Get<double>("$.items[0].result"));
        Assert.Equal(80.0, dataContext.Get<double>("$.items[1].result"));
        Assert.Equal(22.0, dataContext.Get<double>("$.items[2].result"));
    }

    [Fact]
    public async Task ProcessObjectAsync_SingleValue_OK()
    {
        MathNodeConfiguration mathNodeConfiguration = new()
        {
            Path = "$",
            ItemPath = "$.singleValue",
            ItemTargetPath = "$.calculatedValue",
            Operation = MathOperationDto.Multiply,
            Value = 3.0
        };

        var (dataContext, nodeContext) = PrepareTest(mathNodeConfiguration);
        var fn = A.Fake<NodeDelegate>();
        var testee = new MathNode(fn);

        await testee.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        Assert.Equal(45.0, dataContext.Get<double>("$.calculatedValue"));
    }

    [Fact]
    public async Task ProcessObjectAsync_NullInputValue_ThrowsException()
    {
        var logger = A.Fake<IPipelineLogger>();
        var dataContext = new DataContextImpl(JsonDocument.Parse("null"));
        var rootNodeContext = NodeContext.CreateRootNodeContext(fixture.Services.BuildServiceProvider(), logger, dataContext);

        MathNodeConfiguration mathNodeConfiguration = new()
        {
            Path = "$.items[*]",
            ItemPath = "$.value",
            ItemTargetPath = "$.result",
            Operation = MathOperationDto.Add,
            Value = 5.0
        };

        var nodeContext = rootNodeContext.RegisterChildNode("Math", 0, mathNodeConfiguration, dataContext);
        var fn = A.Fake<NodeDelegate>();
        var testee = new MathNode(fn);

        await Assert.ThrowsAsync<PipelineExecutionException>(() => testee.ProcessObjectAsync(dataContext, nodeContext));
    }

    [Fact]
    public async Task ProcessObjectAsync_NoSourceData_Warning()
    {
        MathNodeConfiguration mathNodeConfiguration = new()
        {
            Path = "$.nonexistent[*]",
            ItemPath = "$.value",
            ItemTargetPath = "$.result",
            Operation = MathOperationDto.Add,
            Value = 5.0
        };

        var (dataContext, nodeContext) = PrepareTest(mathNodeConfiguration);
        var fn = A.Fake<NodeDelegate>();
        var testee = new MathNode(fn);

        await testee.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustNotHaveHappened();
    }

    [Fact]
    public async Task ProcessObjectAsync_NoValue_ThrowsException()
    {
        MathNodeConfiguration mathNodeConfiguration = new()
        {
            Path = "$.items[*]",
            ItemPath = "$.value",
            ItemTargetPath = "$.result",
            Operation = MathOperationDto.Add,
            ValuePath = "$.nonexistent"
        };

        var (dataContext, nodeContext) = PrepareTest(mathNodeConfiguration);
        var fn = A.Fake<NodeDelegate>();
        var testee = new MathNode(fn);

        await Assert.ThrowsAsync<PipelineExecutionException>(() => testee.ProcessObjectAsync(dataContext, nodeContext));
    }

    [Fact]
    public async Task ProcessObjectAsync_NoNumericValueAtItemPath_Warning()
    {
        var logger = A.Fake<IPipelineLogger>();
        var seed = new
        {
            items = new object[]
            {
                new { value = (double?)null },
                new { value = (double?)20.0 }
            }
        };
        var json = JsonSerializer.Serialize(seed, SystemTextJsonOptions.Default);
        var dataContext = new DataContextImpl(JsonDocument.Parse(json));

        MathNodeConfiguration mathNodeConfiguration = new()
        {
            Path = "$.items[*]",
            ItemPath = "$.value",
            ItemTargetPath = "$.result",
            Operation = MathOperationDto.Add,
            Value = 5.0
        };

        var rootNodeContext = NodeContext.CreateRootNodeContext(fixture.Services.BuildServiceProvider(), logger, dataContext);
        var nodeContext = rootNodeContext.RegisterChildNode("Math", 0, mathNodeConfiguration, dataContext);
        var fn = A.Fake<NodeDelegate>();
        var testee = new MathNode(fn);

        await testee.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        Assert.False(dataContext.Exists("$.items[0].result"));
        Assert.Equal(25.0, dataContext.Get<double>("$.items[1].result"));
    }

    [Fact]
    public async Task ProcessObjectAsync_NumericStringValue_ParsedAndComputed()
    {
        // Characterizes the numeric-string read path (a JSON string that holds a number):
        // it is parsed as a double under invariant culture and the operation is applied.
        var logger = A.Fake<IPipelineLogger>();
        var seed = new
        {
            items = new object[]
            {
                new { value = "10.5" },
                new { value = "20" }
            }
        };
        var json = JsonSerializer.Serialize(seed, SystemTextJsonOptions.Default);
        var dataContext = new DataContextImpl(JsonDocument.Parse(json));

        MathNodeConfiguration mathNodeConfiguration = new()
        {
            Path = "$.items[*]",
            ItemPath = "$.value",
            ItemTargetPath = "$.result",
            Operation = MathOperationDto.Add,
            Value = 5.0
        };

        var rootNodeContext = NodeContext.CreateRootNodeContext(fixture.Services.BuildServiceProvider(), logger, dataContext);
        var nodeContext = rootNodeContext.RegisterChildNode("Math", 0, mathNodeConfiguration, dataContext);
        var fn = A.Fake<NodeDelegate>();
        var testee = new MathNode(fn);

        await testee.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        Assert.Equal(15.5, dataContext.Get<double>("$.items[0].result"));
        Assert.Equal(25.0, dataContext.Get<double>("$.items[1].result"));
    }

    [Fact]
    public async Task ProcessObjectAsync_NonNumericStringValue_Skipped()
    {
        // Characterizes the non-numeric read path: a string that is not a number is
        // skipped (warning), and processing continues with the remaining items.
        var logger = A.Fake<IPipelineLogger>();
        var seed = new
        {
            items = new object[]
            {
                new { value = "abc" },
                new { value = 20.0 }
            }
        };
        var json = JsonSerializer.Serialize(seed, SystemTextJsonOptions.Default);
        var dataContext = new DataContextImpl(JsonDocument.Parse(json));

        MathNodeConfiguration mathNodeConfiguration = new()
        {
            Path = "$.items[*]",
            ItemPath = "$.value",
            ItemTargetPath = "$.result",
            Operation = MathOperationDto.Add,
            Value = 5.0
        };

        var rootNodeContext = NodeContext.CreateRootNodeContext(fixture.Services.BuildServiceProvider(), logger, dataContext);
        var nodeContext = rootNodeContext.RegisterChildNode("Math", 0, mathNodeConfiguration, dataContext);
        var fn = A.Fake<NodeDelegate>();
        var testee = new MathNode(fn);

        await testee.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        Assert.False(dataContext.Exists("$.items[0].result"));
        Assert.Equal(25.0, dataContext.Get<double>("$.items[1].result"));
    }

    [Fact]
    public async Task ProcessObjectAsync_DivideByZero_ReturnsInfinity()
    {
        MathNodeConfiguration mathNodeConfiguration = new()
        {
            Path = "$.items[0]",
            ItemPath = "$.value",
            ItemTargetPath = "$.result",
            Operation = MathOperationDto.Divide,
            Value = 0.0
        };

        var (dataContext, nodeContext) = PrepareTest(mathNodeConfiguration);
        var fn = A.Fake<NodeDelegate>();
        var testee = new MathNode(fn);

        await testee.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        Assert.True(double.IsInfinity(dataContext.Get<double>("$.items[0].result")));
    }

    [Fact]
    public async Task ProcessObjectAsync_UnsupportedOperation_ThrowsException()
    {
        MathNodeConfiguration mathNodeConfiguration = new()
        {
            Path = "$.items[0]",
            ItemPath = "$.value",
            ItemTargetPath = "$.result",
            Operation = (MathOperationDto)999,
            Value = 5.0
        };

        var (dataContext, nodeContext) = PrepareTest(mathNodeConfiguration);
        var fn = A.Fake<NodeDelegate>();
        var testee = new MathNode(fn);

        await Assert.ThrowsAsync<NotSupportedException>(() => testee.ProcessObjectAsync(dataContext, nodeContext));
    }

    [Fact]
    public async Task ProcessObjectAsync_NegativeNumbers_OK()
    {
        var logger = A.Fake<IPipelineLogger>();
        var seed = new
        {
            items = new[]
            {
                new { value = -10.0 },
                new { value = -5.5 }
            }
        };
        var json = JsonSerializer.Serialize(seed, SystemTextJsonOptions.Default);
        var dataContext = new DataContextImpl(JsonDocument.Parse(json));

        MathNodeConfiguration mathNodeConfiguration = new()
        {
            Path = "$.items[*]",
            ItemPath = "$.value",
            ItemTargetPath = "$.result",
            Operation = MathOperationDto.Multiply,
            Value = -2.0
        };

        var rootNodeContext = NodeContext.CreateRootNodeContext(fixture.Services.BuildServiceProvider(), logger, dataContext);
        var nodeContext = rootNodeContext.RegisterChildNode("Math", 0, mathNodeConfiguration, dataContext);
        var fn = A.Fake<NodeDelegate>();
        var testee = new MathNode(fn);

        await testee.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        Assert.Equal(20.0, dataContext.Get<double>("$.items[0].result"));
        Assert.Equal(11.0, dataContext.Get<double>("$.items[1].result"));
    }

    [Fact]
    public async Task ProcessObjectAsync_DecimalPrecision_OK()
    {
        var logger = A.Fake<IPipelineLogger>();
        var seed = new
        {
            items = new[]
            {
                new { value = 0.1 },
                new { value = 0.2 }
            }
        };
        var json = JsonSerializer.Serialize(seed, SystemTextJsonOptions.Default);
        var dataContext = new DataContextImpl(JsonDocument.Parse(json));

        MathNodeConfiguration mathNodeConfiguration = new()
        {
            Path = "$.items[*]",
            ItemPath = "$.value",
            ItemTargetPath = "$.result",
            Operation = MathOperationDto.Add,
            Value = 0.3
        };

        var rootNodeContext = NodeContext.CreateRootNodeContext(fixture.Services.BuildServiceProvider(), logger, dataContext);
        var nodeContext = rootNodeContext.RegisterChildNode("Math", 0, mathNodeConfiguration, dataContext);
        var fn = A.Fake<NodeDelegate>();
        var testee = new MathNode(fn);

        await testee.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        Assert.Equal(0.4, dataContext.Get<double>("$.items[0].result"), 1);
        Assert.Equal(0.5, dataContext.Get<double>("$.items[1].result"), 1);
    }

    [Fact]
    public async Task ProcessObjectAsync_Modulo_WithValue_OK()
    {
        MathNodeConfiguration mathNodeConfiguration = new()
        {
            Path = "$.items[*]",
            ItemPath = "$.value",
            ItemTargetPath = "$.result",
            Operation = MathOperationDto.Modulo,
            Value = 3.0
        };

        var (dataContext, nodeContext) = PrepareTest(mathNodeConfiguration);
        var fn = A.Fake<NodeDelegate>();
        var testee = new MathNode(fn);

        await testee.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        Assert.Equal(1.0, dataContext.Get<double>("$.items[0].result"));
        Assert.Equal(2.0, dataContext.Get<double>("$.items[1].result"));
        Assert.Equal(2.5, dataContext.Get<double>("$.items[2].result"));
    }

    [Fact]
    public async Task ProcessObjectAsync_Modulo_WithValuePath_OK()
    {
        MathNodeConfiguration mathNodeConfiguration = new()
        {
            Path = "$.items[*]",
            ItemPath = "$.value",
            ItemTargetPath = "$.result",
            Operation = MathOperationDto.Modulo,
            ValuePath = "$.globalMultiplier"
        };

        var (dataContext, nodeContext) = PrepareTest(mathNodeConfiguration);
        var fn = A.Fake<NodeDelegate>();
        var testee = new MathNode(fn);

        await testee.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        Assert.Equal(2.0, dataContext.Get<double>("$.items[0].result"));
        Assert.Equal(0.0, dataContext.Get<double>("$.items[1].result"));
        Assert.Equal(1.5, dataContext.Get<double>("$.items[2].result"));
    }

    [Fact]
    public async Task ProcessObjectAsync_Modulo_WithZero_ReturnsNaN()
    {
        MathNodeConfiguration mathNodeConfiguration = new()
        {
            Path = "$.items[0]",
            ItemPath = "$.value",
            ItemTargetPath = "$.result",
            Operation = MathOperationDto.Modulo,
            Value = 0.0
        };

        var (dataContext, nodeContext) = PrepareTest(mathNodeConfiguration);
        var fn = A.Fake<NodeDelegate>();
        var testee = new MathNode(fn);

        await testee.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        Assert.True(double.IsNaN(dataContext.Get<double>("$.items[0].result")));
    }

    [Fact]
    public async Task ProcessObjectAsync_Modulo_WithNegativeNumbers_OK()
    {
        var logger = A.Fake<IPipelineLogger>();
        var seed = new
        {
            items = new[]
            {
                new { value = -10.0 },
                new { value = -7.0 },
                new { value = 13.0 }
            }
        };
        var json = JsonSerializer.Serialize(seed, SystemTextJsonOptions.Default);
        var dataContext = new DataContextImpl(JsonDocument.Parse(json));

        MathNodeConfiguration mathNodeConfiguration = new()
        {
            Path = "$.items[*]",
            ItemPath = "$.value",
            ItemTargetPath = "$.result",
            Operation = MathOperationDto.Modulo,
            Value = 3.0
        };

        var rootNodeContext = NodeContext.CreateRootNodeContext(fixture.Services.BuildServiceProvider(), logger, dataContext);
        var nodeContext = rootNodeContext.RegisterChildNode("Math", 0, mathNodeConfiguration, dataContext);
        var fn = A.Fake<NodeDelegate>();
        var testee = new MathNode(fn);

        await testee.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        Assert.Equal(-1.0, dataContext.Get<double>("$.items[0].result"));
        Assert.Equal(-1.0, dataContext.Get<double>("$.items[1].result"));
        Assert.Equal(1.0, dataContext.Get<double>("$.items[2].result"));
    }

    [Fact]
    public async Task ProcessObjectAsync_Round_ToInteger_OK()
    {
        MathNodeConfiguration mathNodeConfiguration = new()
        {
            Path = "$.values[*]",
            ItemPath = "$.amount",
            ItemTargetPath = "$.rounded",
            Operation = MathOperationDto.Round,
            DecimalPlaces = 0
        };

        var (dataContext, nodeContext) = PrepareRoundingTest(mathNodeConfiguration);
        var fn = A.Fake<NodeDelegate>();
        var testee = new MathNode(fn);

        await testee.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        Assert.Equal(3.0, dataContext.Get<double>("$.values[0].rounded"));
        Assert.Equal(3.0, dataContext.Get<double>("$.values[1].rounded"));
        Assert.Equal(11.0, dataContext.Get<double>("$.values[2].rounded"));
        Assert.Equal(123.0, dataContext.Get<double>("$.values[3].rounded"));
        Assert.Equal(0.0, dataContext.Get<double>("$.values[4].rounded"));
    }

    [Fact]
    public async Task ProcessObjectAsync_Round_ToTwoDecimalPlaces_OK()
    {
        MathNodeConfiguration mathNodeConfiguration = new()
        {
            Path = "$.values[*]",
            ItemPath = "$.amount",
            ItemTargetPath = "$.rounded",
            Operation = MathOperationDto.Round,
            DecimalPlaces = 2
        };

        var (dataContext, nodeContext) = PrepareRoundingTest(mathNodeConfiguration);
        var fn = A.Fake<NodeDelegate>();
        var testee = new MathNode(fn);

        await testee.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        Assert.Equal(3.14, dataContext.Get<double>("$.values[0].rounded"));
        Assert.Equal(2.68, dataContext.Get<double>("$.values[1].rounded"));
        Assert.Equal(11.0, dataContext.Get<double>("$.values[2].rounded"));
        Assert.Equal(123.46, dataContext.Get<double>("$.values[3].rounded"));
        Assert.Equal(0.12, dataContext.Get<double>("$.values[4].rounded"));
    }

    [Fact]
    public async Task ProcessObjectAsync_Round_ToFourDecimalPlaces_OK()
    {
        MathNodeConfiguration mathNodeConfiguration = new()
        {
            Path = "$.values[*]",
            ItemPath = "$.amount",
            ItemTargetPath = "$.rounded",
            Operation = MathOperationDto.Round,
            DecimalPlaces = 4
        };

        var (dataContext, nodeContext) = PrepareRoundingTest(mathNodeConfiguration);
        var fn = A.Fake<NodeDelegate>();
        var testee = new MathNode(fn);

        await testee.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        Assert.Equal(3.1416, dataContext.Get<double>("$.values[0].rounded"));
        Assert.Equal(2.6789, dataContext.Get<double>("$.values[1].rounded"));
        Assert.Equal(10.999, dataContext.Get<double>("$.values[2].rounded"));
        Assert.Equal(123.4568, dataContext.Get<double>("$.values[3].rounded"));
        Assert.Equal(0.1234, dataContext.Get<double>("$.values[4].rounded"));
    }

    [Fact]
    public async Task ProcessObjectAsync_Round_SingleValue_OK()
    {
        MathNodeConfiguration mathNodeConfiguration = new()
        {
            Path = "$",
            ItemPath = "$.singleAmount",
            ItemTargetPath = "$.roundedAmount",
            Operation = MathOperationDto.Round,
            DecimalPlaces = 1
        };

        var (dataContext, nodeContext) = PrepareRoundingTest(mathNodeConfiguration);
        var fn = A.Fake<NodeDelegate>();
        var testee = new MathNode(fn);

        await testee.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        Assert.Equal(15.7, dataContext.Get<double>("$.roundedAmount"));
    }

    [Fact]
    public async Task ProcessObjectAsync_Round_NegativeNumbers_OK()
    {
        var logger = A.Fake<IPipelineLogger>();
        var seed = new
        {
            negativeValues = new[]
            {
                new { amount = -3.14159 },
                new { amount = -2.67891 },
                new { amount = -0.5555 }
            }
        };
        var json = JsonSerializer.Serialize(seed, SystemTextJsonOptions.Default);
        var dataContext = new DataContextImpl(JsonDocument.Parse(json));

        MathNodeConfiguration mathNodeConfiguration = new()
        {
            Path = "$.negativeValues[*]",
            ItemPath = "$.amount",
            ItemTargetPath = "$.rounded",
            Operation = MathOperationDto.Round,
            DecimalPlaces = 2
        };

        var rootNodeContext = NodeContext.CreateRootNodeContext(fixture.Services.BuildServiceProvider(), logger, dataContext);
        var nodeContext = rootNodeContext.RegisterChildNode("Math", 0, mathNodeConfiguration, dataContext);
        var fn = A.Fake<NodeDelegate>();
        var testee = new MathNode(fn);

        await testee.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        Assert.Equal(-3.14, dataContext.Get<double>("$.negativeValues[0].rounded"));
        Assert.Equal(-2.68, dataContext.Get<double>("$.negativeValues[1].rounded"));
        Assert.Equal(-0.56, dataContext.Get<double>("$.negativeValues[2].rounded"));
    }

    [Fact]
    public async Task ProcessObjectAsync_Round_ZeroDecimalPlaces_DefaultBehavior()
    {
        MathNodeConfiguration mathNodeConfiguration = new()
        {
            Path = "$.values[0]",
            ItemPath = "$.amount",
            ItemTargetPath = "$.rounded",
            Operation = MathOperationDto.Round
        };

        var (dataContext, nodeContext) = PrepareRoundingTest(mathNodeConfiguration);
        var fn = A.Fake<NodeDelegate>();
        var testee = new MathNode(fn);

        await testee.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        Assert.Equal(3.0, dataContext.Get<double>("$.values[0].rounded"));
    }

    [Fact]
    public async Task ProcessObjectAsync_Round_ExcessiveDecimalPlaces_OK()
    {
        MathNodeConfiguration mathNodeConfiguration = new()
        {
            Path = "$.values[0]",
            ItemPath = "$.amount",
            ItemTargetPath = "$.rounded",
            Operation = MathOperationDto.Round,
            DecimalPlaces = 10
        };

        var (dataContext, nodeContext) = PrepareRoundingTest(mathNodeConfiguration);
        var fn = A.Fake<NodeDelegate>();
        var testee = new MathNode(fn);

        await testee.ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        Assert.Equal(3.14159, dataContext.Get<double>("$.values[0].rounded"));
    }

    // ---- roundingMode (AB#10644) ----

    private (IDataContext, INodeContext, IPipelineLogger) PrepareRoundingModeTest(
        MathNodeConfiguration mathNodeConfiguration, params object[] amounts)
    {
        var logger = A.Fake<IPipelineLogger>();
        var seed = new { values = amounts.Select(a => new { amount = a }).ToArray() };
        var json = JsonSerializer.Serialize(seed, SystemTextJsonOptions.Default);
        var dataContext = new DataContextImpl(JsonDocument.Parse(json));
        var rootNodeContext = NodeContext.CreateRootNodeContext(fixture.Services.BuildServiceProvider(), logger, dataContext);
        var nodeContext = rootNodeContext.RegisterChildNode("Math", 0, mathNodeConfiguration, dataContext);
        return (dataContext, nodeContext, logger);
    }

    private static MathNodeConfiguration RoundConfiguration(MathRoundingModeDto? roundingMode, int decimalPlaces = 2)
    {
        var configuration = new MathNodeConfiguration
        {
            Path = "$.values[*]",
            ItemPath = "$.amount",
            ItemTargetPath = "$.rounded",
            Operation = MathOperationDto.Round,
            DecimalPlaces = decimalPlaces
        };
        return roundingMode is null ? configuration : configuration with { RoundingMode = roundingMode.Value };
    }

    [Theory]
    [InlineData(0.005, 0.01)]
    [InlineData(2.675, 2.68)]
    [InlineData(-2.675, -2.68)]
    [InlineData(1.005, 1.01)]
    [InlineData(2.665, 2.67)]
    [InlineData(-0.005, -0.01)]
    [InlineData(2.674, 2.67)]
    [InlineData(0.125, 0.13)]
    [InlineData(-1.005, -1.01)]
    [InlineData(10.0, 10.0)]
    public async Task ProcessObjectAsync_Round_HalfUp_RoundsMidpointAwayFromZero(double amount, double expected)
    {
        var (dataContext, nodeContext, _) = PrepareRoundingModeTest(RoundConfiguration(MathRoundingModeDto.HalfUp), amount);
        var fn = A.Fake<NodeDelegate>();

        await new MathNode(fn).ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        Assert.Equal(expected, dataContext.Get<double>("$.values[0].rounded"));
    }

    [Theory]
    [InlineData("0.005", 0.01)]
    [InlineData("2.675", 2.68)]
    [InlineData("-2.675", -2.68)]
    [InlineData("1.005", 1.01)]
    [InlineData("2.665", 2.67)]
    public async Task ProcessObjectAsync_Round_HalfUp_NumericString_RoundsMidpointAwayFromZero(string amount, double expected)
    {
        var (dataContext, nodeContext, _) = PrepareRoundingModeTest(RoundConfiguration(MathRoundingModeDto.HalfUp), amount);
        var fn = A.Fake<NodeDelegate>();

        await new MathNode(fn).ProcessObjectAsync(dataContext, nodeContext);

        Assert.Equal(expected, dataContext.Get<double>("$.values[0].rounded"));
    }

    [Fact]
    public async Task ProcessObjectAsync_Round_HalfUp_WritesJsonNumber()
    {
        var (dataContext, nodeContext, _) = PrepareRoundingModeTest(RoundConfiguration(MathRoundingModeDto.HalfUp), 2.675);

        await new MathNode(A.Fake<NodeDelegate>()).ProcessObjectAsync(dataContext, nodeContext);

        var rounded = dataContext.Get<System.Text.Json.Nodes.JsonNode>("$.values[0].rounded");
        Assert.Equal(JsonValueKind.Number, rounded!.GetValueKind());
        Assert.Equal("2.68", rounded.ToJsonString());
    }

    // Regression pins: without roundingMode, and with ToEven, Round keeps banker's rounding on double, i.e.
    // Math.Round(double, int). That scales by 10^decimalPlaces in binary first, so 2.675 (2.67499... in binary)
    // becomes 267.5 and rounds to 2.68, while 0.005, 1.005 and 2.665 end on the even or lower cent.
    [Theory]
    [InlineData(null, 0.005, 0.0)]
    [InlineData(null, 2.675, 2.68)]
    [InlineData(null, -2.675, -2.68)]
    [InlineData(null, 1.005, 1.0)]
    [InlineData(null, 2.665, 2.66)]
    [InlineData(null, 0.125, 0.12)]
    [InlineData(null, -1.005, -1.0)]
    [InlineData(MathRoundingModeDto.ToEven, 0.005, 0.0)]
    [InlineData(MathRoundingModeDto.ToEven, 2.675, 2.68)]
    [InlineData(MathRoundingModeDto.ToEven, -2.675, -2.68)]
    [InlineData(MathRoundingModeDto.ToEven, 1.005, 1.0)]
    [InlineData(MathRoundingModeDto.ToEven, 2.665, 2.66)]
    [InlineData(MathRoundingModeDto.ToEven, 0.125, 0.12)]
    public async Task ProcessObjectAsync_Round_ToEvenOrDefault_KeepsBankersRoundingOnDouble(
        MathRoundingModeDto? roundingMode, double amount, double expected)
    {
        var (dataContext, nodeContext, _) = PrepareRoundingModeTest(RoundConfiguration(roundingMode), amount);

        await new MathNode(A.Fake<NodeDelegate>()).ProcessObjectAsync(dataContext, nodeContext);

        Assert.Equal(expected, dataContext.Get<double>("$.values[0].rounded"));
        // bit for bit the value Math.Round(double, int) gave up to .NET 10; .NET 11 rounds the exact binary value
        // instead (2.675 -> 2.67), so the oracle is LegacyNumeric.Round, which keeps the scaling of .NET 10
        Assert.Equal(Meshmakers.Common.Shared.LegacyNumeric.Round(amount, 2),
            dataContext.Get<double>("$.values[0].rounded"));
    }

    [Fact]
    public void MathNodeConfiguration_RoundingMode_DefaultsToToEven()
    {
        Assert.Equal(MathRoundingModeDto.ToEven, RoundConfiguration(null).RoundingMode);
    }

    [Theory]
    [InlineData(1e30)]
    [InlineData(-1e30)]
    [InlineData(double.MaxValue)]
    public async Task ProcessObjectAsync_Round_HalfUp_ValueOutsideDecimalRange_WarnsNamingPathAndSkips(double amount)
    {
        var (dataContext, nodeContext, logger) =
            PrepareRoundingModeTest(RoundConfiguration(MathRoundingModeDto.HalfUp), amount, 2.675);
        var fn = A.Fake<NodeDelegate>();

        await new MathNode(fn).ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        Assert.False(dataContext.Exists("$.values[0].rounded"));
        Assert.Equal(2.68, dataContext.Get<double>("$.values[1].rounded"));
        A.CallTo(() => logger.Warning(A<string>._, A<string>._,
                A<string>.That.Contains("outside the decimal range"),
                A<object[]>.That.Matches(args => args.Contains("$.amount") && args.Contains("$.values[*]"))))
            .MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    public async Task ProcessObjectAsync_Round_HalfUp_NonFiniteValue_WarnsNamingPathAndSkips(string amount)
    {
        var (dataContext, nodeContext, logger) =
            PrepareRoundingModeTest(RoundConfiguration(MathRoundingModeDto.HalfUp), amount, 0.005);
        var fn = A.Fake<NodeDelegate>();

        await new MathNode(fn).ProcessObjectAsync(dataContext, nodeContext);

        A.CallTo(() => fn.Invoke(dataContext, nodeContext)).MustHaveHappenedOnceExactly();
        Assert.False(dataContext.Exists("$.values[0].rounded"));
        Assert.Equal(0.01, dataContext.Get<double>("$.values[1].rounded"));
        A.CallTo(() => logger.Warning(A<string>._, A<string>._,
                A<string>.That.Contains("outside the decimal range"),
                A<object[]>.That.Matches(args => args.Contains("$.amount") && args.Contains("$.values[*]"))))
            .MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData(29)]
    [InlineData(-1)]
    public async Task ProcessObjectAsync_Round_HalfUp_DecimalPlacesOutOfRange_FailsWithClearError(int decimalPlaces)
    {
        var (dataContext, nodeContext, _) =
            PrepareRoundingModeTest(RoundConfiguration(MathRoundingModeDto.HalfUp, decimalPlaces), 2.675);
        var fn = A.Fake<NodeDelegate>();

        var exception = await Assert.ThrowsAsync<PipelineExecutionException>(
            () => new MathNode(fn).ProcessObjectAsync(dataContext, nodeContext));

        Assert.Contains("'decimalPlaces'", exception.Message);
        Assert.Contains(decimalPlaces.ToString(System.Globalization.CultureInfo.InvariantCulture), exception.Message);
        Assert.Contains("0..28", exception.Message);
        Assert.Contains(nodeContext.NodePath.ToString(), exception.Message);
        Assert.False(dataContext.Exists("$.values[0].rounded"));
        A.CallTo(() => fn.Invoke(A<IDataContext>._, A<INodeContext>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task ProcessObjectAsync_Round_HalfUp_MaxDecimalPlaces_OK()
    {
        var (dataContext, nodeContext, _) =
            PrepareRoundingModeTest(RoundConfiguration(MathRoundingModeDto.HalfUp, 28), 2.675);

        await new MathNode(A.Fake<NodeDelegate>()).ProcessObjectAsync(dataContext, nodeContext);

        Assert.Equal(2.675, dataContext.Get<double>("$.values[0].rounded"));
    }

    [Theory]
    [InlineData(MathOperationDto.Add, 2.675 + 1.0)]
    [InlineData(MathOperationDto.Subtract, 2.675 - 1.0)]
    [InlineData(MathOperationDto.Multiply, 2.675 * 1.0)]
    [InlineData(MathOperationDto.Divide, 2.675 / 1.0)]
    [InlineData(MathOperationDto.Modulo, 2.675 % 1.0)]
    public async Task ProcessObjectAsync_RoundingModeOnOtherOperation_HasNoEffect(MathOperationDto operation, double expected)
    {
        MathNodeConfiguration configuration = new()
        {
            Path = "$.values[*]",
            ItemPath = "$.amount",
            ItemTargetPath = "$.rounded",
            Operation = operation,
            Value = 1.0,
            // decimalPlaces outside 0..28 must not fail either: both options belong to Round only
            DecimalPlaces = 99,
            RoundingMode = MathRoundingModeDto.HalfUp
        };
        var (dataContext, nodeContext, _) = PrepareRoundingModeTest(configuration, 2.675);

        await new MathNode(A.Fake<NodeDelegate>()).ProcessObjectAsync(dataContext, nodeContext);

        Assert.Equal(expected, dataContext.Get<double>("$.values[0].rounded"));
    }
}
