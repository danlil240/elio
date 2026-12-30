using System.Net.Sockets;
using System.Reflection;
using Renci.SshNet;

namespace Elio.Tests;

/// <summary>
/// What a port forward does when the system could not hand it a connection. It hears of that on a thread of the pool, where
/// an error that nobody catches ends all of Elio.
/// </summary>
public sealed class ForwardListenerTests
{
    public static TheoryData<ForwardedPort> Forwards => [new ForwardedPortLocal("127.0.0.1", "127.0.0.1", 80), new ForwardedPortDynamic("127.0.0.1", 0)];

    [Theory]
    [MemberData(nameof(Forwards), DisableDiscoveryEnumeration = true)]
    public void AConnectionThatFailedBeforeItWasTaken_DoesNotEndElio(ForwardedPort forward)
    {
        // As it is when a forward stops just as someone connects: an error, and no socket that came with it.
        using var failed = new SocketAsyncEventArgs { SocketError = SocketError.InvalidArgument };
        Assert.Null(failed.AcceptSocket);
        MethodInfo completed = forward.GetType().GetMethod("AcceptCompleted", BindingFlags.Instance | BindingFlags.NonPublic)!;

        completed.Invoke(forward, [null, failed]);
    }
}
