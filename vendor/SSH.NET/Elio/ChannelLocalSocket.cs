#nullable enable
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;

using Renci.SshNet.Common;
using Renci.SshNet.Messages.Connection;

namespace Renci.SshNet.Channels
{
    /// <summary>
    /// A channel to a Unix socket on the server, as OpenSSH's <c>ssh -L /here:/there</c> opens them, kept as a queue of
    /// what arrives.
    /// </summary>
    internal sealed class ChannelLocalSocket : ClientChannel, IStreamedChannel
    {
        private readonly BlockingCollection<ArraySegment<byte>> _incoming = new BlockingCollection<ArraySegment<byte>>();
        private readonly ManualResetEvent _answered = new ManualResetEvent(initialState: false);
        private string? _refusal;

        internal ChannelLocalSocket(ISession session, uint localChannelNumber, uint localWindowSize, uint localPacketSize)
            : base(session, localChannelNumber, localWindowSize, localPacketSize)
        {
        }

        public override ChannelTypes ChannelType
        {
            get { return ChannelTypes.DirectTcpip; }
        }

        /// <summary>Asks the server to connect to the socket, and waits until it has.</summary>
        /// <exception cref="SshException">The server does not do that, or nothing listens there.</exception>
        public void Open(string path)
        {
            SendMessage(new ChannelOpenMessage(LocalChannelNumber, LocalWindowSize, LocalPacketSize, new LocalSocketChannelInfo(path)));
            WaitOnHandle(_answered);
            if (!IsOpen)
            {
                throw new SshException(string.IsNullOrEmpty(_refusal) ? "The server did not open the socket." : _refusal);
            }
        }

        /// <inheritdoc />
        public bool TryTake(out ArraySegment<byte> data)
        {
            try
            {
                return _incoming.TryTake(out data, Timeout.Infinite);
            }
            catch (ObjectDisposedException)
            {
                data = default;
                return false;
            }
        }

        protected override void OnOpenConfirmation(uint remoteChannelNumber, uint initialWindowSize, uint maximumPacketSize)
        {
            base.OnOpenConfirmation(remoteChannelNumber, initialWindowSize, maximumPacketSize);
            _ = _answered.Set();
        }

        protected override void OnOpenFailure(uint reasonCode, string description, string language)
        {
            base.OnOpenFailure(reasonCode, description, language);
            _refusal = description;
            _ = _answered.Set();
        }

        protected override void OnData(ArraySegment<byte> data)
        {
            base.OnData(data);

            // The session reuses its buffer for the next message.
            var copy = new byte[data.Count];
            Buffer.BlockCopy(data.Array!, data.Offset, copy, 0, data.Count);
            try
            {
                _incoming.Add(new ArraySegment<byte>(copy));
            }
            catch (InvalidOperationException)
            {
                // Nobody is reading any more.
            }
        }

        protected override void OnEof()
        {
            base.OnEof();
            Finish();
        }

        protected override void OnClose()
        {
            Finish();
            base.OnClose();
        }

        protected override void OnDisconnected()
        {
            base.OnDisconnected();
            Finish();
        }

        protected override void OnErrorOccurred(Exception exp)
        {
            base.OnErrorOccurred(exp);
            Finish();
        }

        private void Finish()
        {
            try
            {
                _incoming.CompleteAdding();
            }
            catch (ObjectDisposedException)
            {
                // Already closed from this side.
            }
        }

        protected override void Dispose(bool disposing)
        {
            Finish();
            base.Dispose(disposing);
        }
    }

    /// <summary>What the server is told to connect to for such a channel.</summary>
    internal sealed class LocalSocketChannelInfo : ChannelOpenInfo
    {
        public const string Name = "direct-streamlocal@openssh.com";

        private readonly byte[] _path;

        public LocalSocketChannelInfo(string path)
        {
            _path = Utf8.GetBytes(path);
        }

        public override string ChannelType
        {
            get { return Name; }
        }

        protected override int BufferCapacity
        {
            get { return base.BufferCapacity + 4 + _path.Length + 4 + 4; }
        }

        protected override void SaveData()
        {
            base.SaveData();

            // After the path come a string and a number that are kept for later use, as OpenSSH's PROTOCOL file has it.
            WriteBinaryString(_path);
            WriteBinaryString(Array.Empty<byte>());
            Write(0u);
        }
    }
}
