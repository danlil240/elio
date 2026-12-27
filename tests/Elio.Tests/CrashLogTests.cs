using System.Runtime.CompilerServices;
using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

public sealed class CrashLogTests : TempDataDirectoryTest
{
    [Fact]
    public void ACrashIsToldAboutOnce()
    {
        string? report = CrashLog.Write(new InvalidOperationException("the end of it"), closesElio: true);

        Assert.Contains("the end of it", File.ReadAllText(report!), StringComparison.Ordinal);
        Assert.Equal(report, CrashLog.TakeUnseen());
        Assert.Null(CrashLog.TakeUnseen());
    }

    [Fact]
    public void AnErrorThatDidNotCloseElio_IsWrittenDownButNotTakenForACrash()
    {
        string? report = CrashLog.Write(new IOException("a read nobody waited for"), closesElio: false);

        Assert.Contains("a read nobody waited for", File.ReadAllText(report!), StringComparison.Ordinal);
        Assert.Null(CrashLog.TakeUnseen());
    }

    [Fact]
    public void ErrorsThatDidNotCloseElio_DoNotPushOutTheReportOfACrash()
    {
        string? crash = CrashLog.Write(new InvalidOperationException("the end of it"), closesElio: true);
        for (int i = 0; i < 15; i++)
        {
            Assert.NotNull(CrashLog.Write(new IOException("a read nobody waited for"), closesElio: false));

            // The time, down to the millisecond, is the name of the file.
            Thread.Sleep(2);
        }

        Assert.Equal(10, Directory.GetFiles(ElioPaths.LogDirectory, "error-*.log").Length);
        Assert.Equal(crash, CrashLog.TakeUnseen());
    }
}

/// <summary>
/// The window's tests leave errors behind that nobody waited for, such as a read that ends with its connection. They
/// come to light whenever memory is cleared up, which can be during any later test, and must not be written into its folder.
/// </summary>
[Collection(WindowCollection.Name)]
public sealed class CrashLogInTestsTests(WindowFixture app) : TempDataDirectoryTest
{
    [Fact]
    public void WhatATestLeavesBehind_IsNotWrittenIntoTheFolderOfALaterOne()
    {
        app.Run(_ => { });

        bool seen = false;
        void Note(object? sender, UnobservedTaskExceptionEventArgs e) => seen |= e.Exception.InnerException is IOException { Message: "left behind" };
        TaskScheduler.UnobservedTaskException += Note;
        try
        {
            LeaveBehind();
            for (int round = 0; round < 100 && !seen; round++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Note;
        }

        Assert.True(seen, "The error did not come to light.");
        Assert.False(Directory.Exists(ElioPaths.LogDirectory));
    }

    // In a method of its own, so that nothing holds on to the task when memory is cleared up.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LeaveBehind() => _ = Task.FromException(new IOException("left behind"));
}
