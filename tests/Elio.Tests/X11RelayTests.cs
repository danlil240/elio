using System.Net;
using System.Net.Sockets;
using System.Text;
using Elio.Connections;
using Renci.SshNet.Common;

namespace Elio.Tests;

/// <summary>The way between a program on a server and the display of this computer, with a stand-in at each end.</summary>
public sealed class X11RelayTests
{
    private const string Cookie = "00112233445566778899aabbccddeeff";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhateverGoesWrongOnTheWayToTheProgram_EndsItsConnectionAndNothingElse(bool sending)
    {
        // What the display says is taken there by a thread of its own, and an error that nobody takes on it ends all of Elio.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var here = new X11Display("127.0.0.1", null, ((IPEndPoint)listener.LocalEndpoint).Port - 6000, 0);
        var channel = new FaultyChannel { FailsToWrite = sending, FailsToClose = !sending };
        Task serving = Task.Run(() => X11Relay.Serve(channel, here, Cookie));

        using TcpClient program = await listener.AcceptTcpClientAsync().WaitAsync(Fuzz.Patience);
        NetworkStream display = program.GetStream();
        byte[] opening = new byte[6];
        await display.ReadExactlyAsync(opening).AsTask().WaitAsync(Fuzz.Patience);
        Assert.Equal(FaultyChannel.Opening[..6], opening);
        if (sending) await display.WriteAsync("a key was pressed"u8.ToArray());
        else program.Client.Shutdown(SocketShutdown.Send);

        await channel.Closed.WaitAsync(Fuzz.Patience);
        await serving.WaitAsync(Fuzz.Patience);
        await display.CopyToAsync(Stream.Null).WaitAsync(Fuzz.Patience);
    }

    /// <summary>A channel to a program that opens a window and then says nothing more, over a connection that fails.</summary>
    private sealed class FaultyChannel : Stream
    {
        private readonly MemoryStream _said = new(Opening);
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>How a program introduces itself: the order of its bytes, the version, and the cookie with its name.</summary>
        public static byte[] Opening { get; } =
            [(byte)'l', 0, 11, 0, 0, 0, 18, 0, 16, 0, 0, 0, .. Encoding.ASCII.GetBytes(X11Relay.CookieMethod), 0, 0, .. Convert.FromHexString(Cookie)];

        public bool FailsToWrite { get; init; }

        public bool FailsToClose { get; init; }

        public Task Closed => _closed.Task;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = _said.Read(buffer, offset, count);
            if (read == 0) _closed.Task.Wait();
            return read;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            // In the library's words, once the connection is gone.
            if (FailsToWrite) throw new SshConnectionException("Client not connected.");
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && _closed.TrySetResult() && FailsToClose) throw new ArgumentNullException(nameof(disposing));
        }
    }
}
