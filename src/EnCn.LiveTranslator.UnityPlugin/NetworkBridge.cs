#nullable disable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
namespace EnCn.LiveTranslator.UnityPlugin
{
    internal sealed class NetworkBridge
    {
        private readonly int _port;
        private readonly ConcurrentQueue<WireMessage> _outbound = new ConcurrentQueue<WireMessage>();
        private readonly ConcurrentQueue<WireMessage> _inbound = new ConcurrentQueue<WireMessage>();
        private volatile bool _running;
        private Thread _thread;
        private readonly object _clientGate = new object();
        private TcpClient _client;

        public NetworkBridge(int port)
        {
            _port = port;
        }

        public void Start()
        {
            if (_port==0) return;
            _running = true;
            _thread = new Thread(Run) { IsBackground = true, Name = "EnCnUnityTranslatorBridge" };
            _thread.Start();
        }

        public void Stop()
        {
            _running = false;
            lock (_clientGate)
            {
                try { _client?.Close(); } catch { }
            }
            if (_thread != null)
            {
                _thread.Join(1000);
            }
        }

        public void Send(WireMessage message)
        {
            if (_port!=0) _outbound.Enqueue(message);
        }

        public bool TryReceive(out WireMessage message)
        {
            return _inbound.TryDequeue(out message);
        }

        private void Run()
        {
            while (_running)
            {
                TcpClient client = null;
                try
                {
                    client = new TcpClient { NoDelay = true };
                    lock (_clientGate)
                    {
                        if (!_running) { client.Close(); break; }
                        _client = client;
                    }
                    client.Connect(IPAddress.Loopback, _port);
                    using (var stream = client.GetStream())
                    {
                        var hello = JsonCodec.Serialize(new WireMessage
                        {
                            Type = "bridge_hello",
                            Id = "0",
                            Kind = "status",
                            Text = "reconnect",
                            ProcessId = System.Diagnostics.Process.GetCurrentProcess().Id,
                        });
                        stream.Write(hello, 0, hello.Length);
                        stream.WriteByte((byte)'\n');
                        stream.Flush();
                        var incoming = new List<byte>(16384);
                        var buffer = new byte[16384];
                        while (_running && client.Connected)
                        {
                            // FIN carries no application bytes. DataAvailable alone
                            // cannot observe EOF while a still game sends nothing.
                            if (client.Client.Poll(0, SelectMode.SelectRead) && client.Available == 0)
                                throw new IOException("Controller connection closed.");
                            WireMessage message;
                            while (_outbound.TryDequeue(out message))
                            {
                                try
                                {
                                    var payload = JsonCodec.Serialize(message);
                                    stream.Write(payload, 0, payload.Length);
                                    stream.WriteByte((byte)'\n');
                                    stream.Flush();
                                }
                                catch
                                {
                                    if (_port!=0) _outbound.Enqueue(message);
                                    throw;
                                }
                            }

                            if (stream.DataAvailable)
                            {
                                var count = stream.Read(buffer, 0, buffer.Length);
                                if (count <= 0)
                                {
                                    throw new IOException("Controller connection closed.");
                                }

                                for (var index = 0; index < count; index++)
                                {
                                    incoming.Add(buffer[index]);
                                }
                                ReadLines(incoming);
                            }
                            else
                            {
                                Thread.Sleep(8);
                            }
                        }
                    }
                }
                catch
                {
                    if (_running)
                    {
                        Thread.Sleep(250);
                    }
                }
                finally
                {
                    lock (_clientGate) { if (ReferenceEquals(_client, client)) _client = null; }
                    if (client != null)
                    {
                        try { client.Close(); } catch { }
                    }
                }
            }
        }

        private void ReadLines(List<byte> incoming)
        {
            while (true)
            {
                var newline = incoming.IndexOf((byte)'\n');
                if (newline < 0)
                {
                    if (incoming.Count > 1048576)
                    {
                        incoming.Clear();
                    }
                    return;
                }

                var line = incoming.GetRange(0, newline).ToArray();
                incoming.RemoveRange(0, newline + 1);
                if (line.Length == 0)
                {
                    continue;
                }

                try
                {
                    var message = JsonCodec.Deserialize(line);
                    if (message != null)
                    {
                        _inbound.Enqueue(message);
                    }
                }
                catch
                {
                }
            }
        }
    }

}
