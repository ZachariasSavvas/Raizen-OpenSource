using System.Text;
using Raizen.Endpoint.Service.Actions;

namespace Raizen.Tests;

public sealed class MsiProcessHelperTests : IDisposable
{
    private readonly string _testDir = Path.Combine(Path.GetTempPath(), "RaizenTest_Msi_" + Guid.NewGuid().ToString("N"));

    public MsiProcessHelperTests()
    {
        Directory.CreateDirectory(_testDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_testDir)) Directory.Delete(_testDir, recursive: true);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(3010, false)]
    [InlineData(1601, true)]
    [InlineData(1603, true)]
    [InlineData(1618, true)]
    [InlineData(9999, true)]
    public void DescribeMsiExitCode_KnownAndUnknown(int code, bool expectKnown)
    {
        var desc = MsiProcessHelper.DescribeMsiExitCode(code);
        if (expectKnown && code != 9999)
            Assert.NotEqual("Unknown error", desc);
        else if (code == 9999)
            Assert.Equal("Unknown error", desc);
    }

    [Fact]
    public void ReadLogTail_ReturnsLastLines()
    {
        var logPath = Path.Combine(_testDir, "test.log");
        var lines = Enumerable.Range(1, 100).Select(i => $"Line {i}").ToArray();
        File.WriteAllLines(logPath, lines);

        var tail = MsiProcessHelper.ReadLogTail(logPath, maxLines: 5);

        Assert.Contains("Line 100", tail);
        Assert.Contains("Line 99", tail);
        Assert.DoesNotContain("Line 1\n", tail);
    }

    [Fact]
    public void ReadLogTail_SmallFile_ReturnsContent()
    {
        var logPath = Path.Combine(_testDir, "small.log");
        File.WriteAllText(logPath, "only line\n");

        var tail = MsiProcessHelper.ReadLogTail(logPath, maxLines: 30);

        Assert.Contains("only line", tail);
    }

    [Fact]
    public void ReadLogTail_MissingFile_ReturnsEmpty()
    {
        var tail = MsiProcessHelper.ReadLogTail(Path.Combine(_testDir, "nope.log"), maxLines: 10);
        Assert.Equal("", tail);
    }

    [Fact]
    public void ReadLogTail_EmptyFile_ReturnsEmpty()
    {
        var logPath = Path.Combine(_testDir, "empty.log");
        File.WriteAllText(logPath, "");

        var tail = MsiProcessHelper.ReadLogTail(logPath, maxLines: 10);
        Assert.Equal("", tail);
    }

    [Fact]
    public void CleanupLogFile_DeletesFile()
    {
        var logPath = Path.Combine(_testDir, "cleanup.log");
        File.WriteAllText(logPath, "data");

        MsiProcessHelper.CleanupLogFile(logPath);

        Assert.False(File.Exists(logPath));
    }

    [Fact]
    public void CleanupLogFile_MissingFile_DoesNotThrow()
    {
        MsiProcessHelper.CleanupLogFile(Path.Combine(_testDir, "gone.log"));
    }

    [Fact]
    public void Truncate_ShortString_Unchanged()
    {
        Assert.Equal("hello", MsiProcessHelper.Truncate("hello", 10));
    }

    [Fact]
    public void Truncate_LongString_Trimmed()
    {
        var result = MsiProcessHelper.Truncate("hello world", 5);
        Assert.Equal("hello...", result);
    }
}
