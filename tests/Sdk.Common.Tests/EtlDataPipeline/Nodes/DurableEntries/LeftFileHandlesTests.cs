using LiteDB;
using Meshmakers.Octo.Sdk.Common.EtlDataPipeline.Nodes.Buffering.EdgeBuffer;
using Microsoft.Extensions.Time.Testing;

namespace Sdk.Common.Tests.EtlDataPipeline.Nodes.DurableEntries;

/// <summary>
///     When a file that is in use is opened again after a failure. A handle that the test keeps open stands for
///     another process: the operating system treats both alike.
/// </summary>
public sealed class LeftFileHandlesTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("litedb-left-handles-");
    private readonly FakeTimeProvider _time = new();
    private readonly LeftFileHandles _leftHandles;
    private Action _onCollect = () => { };
    private int _opened;

    public LeftFileHandlesTests()
    {
        _leftHandles = new LeftFileHandles(_time, () => _onCollect());
    }

    public void Dispose() => _folder.Delete(true);

    [Fact]
    public void FileInUseAfterAFailedWrite_IsCollectedOnce_AndOpenedInTheSameCall()
    {
        using var database = Open("a.db");
        FailWrite(database);
        var left = Hold("a.db");
        _onCollect = left.Dispose;

        Assert.Equal(1, database.Execute(_ => 1));

        Assert.Equal(1, _leftHandles.Collections);
    }

    [Fact]
    public void FailedFirstOpen_IsRememberedForTheNextInstanceOfTheFile()
    {
        var path = Path.Combine(_folder.FullName, "a.db");
        using (var first = new ReopeningLiteDatabase(() => throw new IOException("No space left on device"),
                   fileName: path, leftFileHandles: _leftHandles))
        {
            Assert.Throws<IOException>(first.Open);
        }

        var left = Hold("a.db");
        _onCollect = left.Dispose;

        using var second = Open("a.db");
        second.Open();

        Assert.Equal(1, _leftHandles.Collections);
    }

    [Fact]
    public void FileOpenedAgainAfterAFailure_IsStillCollected_WhenItIsInUseLater()
    {
        // The file opens although a handle is left: LiteDB needs it for itself only to cut off an incomplete last page.
        using (var first = Open("a.db"))
        {
            FailWrite(first);
            first.Open();
        }

        var left = Hold("a.db");
        _onCollect = left.Dispose;

        using var second = Open("a.db");
        second.Open();

        Assert.Equal(1, _leftHandles.Collections);
    }

    [Fact]
    public void FileOpenedAgainAfterAFailure_CostsAtMostOneCollection_WhenSomebodyElseHoldsIt()
    {
        using (var first = Open("a.db"))
        {
            FailWrite(first);
            first.Open();
        }

        for (var hold = 0; hold < 3; hold++)
        {
            using (Hold("a.db"))
            {
                for (var i = 0; i < 10; i++)
                {
                    using var refused = Open("a.db");
                    Assert.Throws<IOException>(refused.Open);
                    _time.Advance(_leftHandles.Delay);
                }
            }

            using var database = Open("a.db");
            database.Open();
        }

        Assert.Equal(1, _leftHandles.Collections);
        Assert.Equal(0, _leftHandles.RememberedFiles);
    }

    [Fact]
    public void ManyFailedFiles_AreForgotten_WhenTheyAreDeleted()
    {
        for (var i = 0; i < 100; i++)
        {
            using var database = Open($"{i}.db");
            FailWrite(database);
            database.Open();
        }

        Assert.Equal(100, _leftHandles.RememberedFiles);
        for (var i = 0; i < 100; i++)
        {
            _leftHandles.Deleted(Path.Combine(_folder.FullName, $"{i}.db"));
        }

        Assert.Equal(0, _leftHandles.RememberedFiles);
    }

    [Fact]
    public void HealthyFileHeldBySomebodyElse_NeverCollects_AndOpensAsSoonAsItIsFree()
    {
        using var database = Open("a.db");
        var other = Hold("a.db");

        for (var i = 1; i <= 20; i++)
        {
            Assert.True(LeftFileHandles.IsInUse(Record.Exception(database.Open)));
            Assert.Equal(i, _opened);
        }

        other.Dispose();
        database.Open();

        Assert.Equal(0, _leftHandles.Collections);
    }

    [Fact]
    public void FailureWithoutAFileInUse_NeverCollects()
    {
        using var database = Open("a.db");

        for (var i = 0; i < 20; i++)
        {
            FailWrite(database);
            Assert.Equal(1, database.Execute(_ => 1));
            _time.Advance(_leftHandles.Delay);
        }

        Assert.Equal(0, _leftHandles.Collections);
    }

    [Fact]
    public void AnotherProcessHoldsTheFile_CollectionsEnd_AndTheFileOpensWhenItIsFree()
    {
        using var database = Open("a.db");
        FailWrite(database);
        var other = Hold("a.db");
        _opened = 0;

        for (var i = 1; i <= 20; i++)
        {
            Assert.True(LeftFileHandles.IsInUse(Record.Exception(() => database.Execute(_ => 1))));
            var openedBefore = _opened;
            var waiting = Assert.Throws<IOException>(() => database.Execute(_ => 1));
            Assert.Contains("still in use after a failure", waiting.Message);
            Assert.Equal(openedBefore, _opened);
            _time.Advance(_leftHandles.Delay);
        }

        Assert.Equal(LeftFileHandles.MaxCollectionsInVain, _leftHandles.Collections);
        other.Dispose();
        Assert.Equal(1, database.Execute(_ => 1));
    }

    [Fact]
    public void SeveralDatabases_ShareTheLimit()
    {
        using var first = Open("a.db");
        using var second = Open("b.db");
        FailWrite(first);
        FailWrite(second);
        using var holdFirst = Hold("a.db");
        using var holdSecond = Hold("b.db");

        Assert.Throws<IOException>(() => first.Execute(_ => 1));
        Assert.Throws<IOException>(() => second.Execute(_ => 1));
        Assert.Equal(1, _leftHandles.Collections);

        _time.Advance(_leftHandles.Delay);
        Assert.Throws<IOException>(() => second.Execute(_ => 1));
        Assert.Throws<IOException>(() => first.Execute(_ => 1));
        Assert.Equal(2, _leftHandles.Collections);
    }

    private ReopeningLiteDatabase Open(string name)
    {
        var path = Path.Combine(_folder.FullName, name);
        return new ReopeningLiteDatabase(() =>
        {
            _opened++;
            return new LiteDatabase(path);
        }, fileName: path, leftFileHandles: _leftHandles);
    }

    private FileStream Hold(string name) => new(Path.Combine(_folder.FullName, name), FileMode.OpenOrCreate,
        FileAccess.ReadWrite, FileShare.None);

    private static void FailWrite(ReopeningLiteDatabase database) =>
        Assert.Throws<IOException>(() => database.Execute<int>(_ => throw new IOException("No space left on device")));
}
