#nullable enable

using System;
using System.IO;
using LancachePrefill.Common;
using NUnit.Framework;

namespace RiotPrefill.Test;

[TestFixture]
public sealed class FullDiskTests
{
    // A file in the place of the log's folder fails the write on every system, as a full disk does.
    [Test]
    public void ALogThatCannotBeWrittenEndsNothing()
    {
        string? previousLogFile = FileLogger.LogFilePath;
        FileLogger.LogFilePath = Path.Combine(typeof(FullDiskTests).Assembly.Location, "app.log");
        try
        {
            Assert.That(() => FileLogger.LogException("Command=prefill", new InvalidOperationException("refused")), Throws.Nothing,
                "a log line that could not be written ended the command that wrote it");
        }
        finally
        {
            FileLogger.LogFilePath = previousLogFile;
        }
    }
}
