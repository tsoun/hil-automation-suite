using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace HilAutomationSuite.Tests
{
    // A POI that follows the setpoint like a first-order system with a
    // little noise, for the end-to-end tests of the runner.
    public sealed class FakePlant
    {
        private readonly object _lock = new();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Random _random = new(1);

        private double _setpointKw;
        private double _outputKw;
        private double _last;

        public double TauSeconds { get; set; } = 0.1;
        public double NoiseKw { get; set; } = 2;

        // Setpoint received over "IEC-104", in kW.
        public void SetSetpointMw(double mw)
        {
            lock (_lock)
            {
                Advance();
                _setpointKw = mw * 1000;
                SetpointsReceived.Add((_clock.Elapsed.TotalSeconds, mw));
            }
        }

        public List<(double AtSeconds, double Mw)> SetpointsReceived { get; } = new();

        public double Output()
        {
            lock (_lock)
            {
                Advance();

                return _outputKw + (_random.NextDouble() - 0.5) * 2 * NoiseKw;
            }
        }

        private void Advance()
        {
            double now = _clock.Elapsed.TotalSeconds;

            double dt = now - _last;

            _last = now;

            _outputKw += (_setpointKw - _outputKw) * (1 - Math.Exp(-dt / TauSeconds));
        }
    }

    // Modbus TCP: answers "read holding registers" with the plant output
    // as I32, high word first, kW x 1000, like the meter.
    public sealed class FakeModbus : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        public FakeModbus(FakePlant plant)
        {
            _listener.Start();

            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;

            _ = Task.Run(async () =>
            {
                while (true)
                {
                    TcpClient client;

                    try { client = await _listener.AcceptTcpClientAsync(); }
                    catch { return; }

                    _ = Task.Run(() => Serve(client, plant));
                }
            });
        }

        public int Port { get; }

        private static void Serve(TcpClient client, FakePlant plant)
        {
            using (client)
            {
                try
                {
                    NetworkStream stream = client.GetStream();

                    byte[] header = new byte[12];

                    while (true)
                    {
                        Read(stream, header, 12);

                        int count = (header[10] << 8) | header[11];

                        int raw = (int)Math.Round(plant.Output() * 1000);

                        ushort[] registers = { (ushort)(raw >> 16), (ushort)(raw & 0xFFFF) };

                        byte[] response = new byte[9 + count * 2];

                        Array.Copy(header, 0, response, 0, 4);

                        int length = 3 + count * 2;

                        response[4] = (byte)(length >> 8);
                        response[5] = (byte)length;
                        response[6] = header[6];
                        response[7] = header[7];
                        response[8] = (byte)(count * 2);

                        for (int i = 0; i < count; i++)
                        {
                            ushort value = i < registers.Length ? registers[i] : (ushort)0;

                            response[9 + i * 2] = (byte)(value >> 8);
                            response[10 + i * 2] = (byte)value;
                        }

                        stream.Write(response);
                    }
                }
                catch
                {
                    // The client went away.
                }
            }
        }

        internal static void Read(Stream stream, byte[] buffer, int count)
        {
            int total = 0;

            while (total < count)
            {
                int read = stream.Read(buffer, total, count - total);

                if (read == 0)
                    throw new EndOfStreamException();

                total += read;
            }
        }

        public void Dispose() => _listener.Stop();
    }

    public enum IecAnswer
    {
        // ACT_CON (cause 7).
        Confirm,

        // Negative ACT_CON (cause 7 with the P/N bit).
        Reject,

        // Unknown IOA (cause 47, negative).
        UnknownIoa,

        // No answer at all.
        Silent
    }

    // IEC-104 server for C_SE_NC_1. Like the real simulator it drops every
    // connection shortly after STARTDT, so the client has to reconnect for
    // each setpoint.
    public sealed class FakeIec : IDisposable
    {
        public IecAnswer Answer { get; set; } = IecAnswer.Confirm;

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        public FakeIec(FakePlant plant, TimeSpan? dropAfterStartDt = null)
        {
            TimeSpan drop = dropAfterStartDt ?? TimeSpan.FromSeconds(0.6);

            _listener.Start();

            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;

            _ = Task.Run(async () =>
            {
                while (true)
                {
                    TcpClient client;

                    try { client = await _listener.AcceptTcpClientAsync(); }
                    catch { return; }

                    Interlocked.Increment(ref _connections);

                    _ = Task.Run(() => Serve(client, plant, drop, this));
                }
            });
        }

        public int Port { get; }

        private int _connections;

        public int Connections => _connections;

        private static void Serve(TcpClient client, FakePlant plant, TimeSpan drop, FakeIec server)
        {
            using (client)
            {
                try
                {
                    NetworkStream stream = client.GetStream();

                    DateTime? closeAt = null;

                    byte[] header = new byte[2];

                    while (true)
                    {
                        if (closeAt != null && DateTime.UtcNow >= closeAt)
                            return;

                        if (!stream.DataAvailable)
                        {
                            Thread.Sleep(5);
                            continue;
                        }

                        FakeModbus.Read(stream, header, 2);

                        byte[] apdu = new byte[header[1]];

                        FakeModbus.Read(stream, apdu, apdu.Length);

                        if ((apdu[0] & 0x01) == 0)
                        {
                            // I-frame: the ASDU starts after the 4 control
                            // bytes. Type 50 has the float at offset 9.
                            if (apdu[4] == 50)
                            {
                                float mw = BitConverter.ToSingle(apdu, 13);

                                IecAnswer answer = server.Answer;

                                if (answer is IecAnswer.Confirm)
                                    plant.SetSetpointMw(mw);

                                if (answer is not IecAnswer.Silent)
                                {
                                    // The same ASDU back, with the cause changed.
                                    byte[] asdu = apdu[4..];

                                    asdu[2] = answer switch
                                    {
                                        IecAnswer.Confirm => 7,
                                        IecAnswer.Reject => 7 | 0x40,
                                        _ => 47 | 0x40,
                                    };

                                    byte[] frame = new byte[6 + asdu.Length];

                                    frame[0] = 0x68;
                                    frame[1] = (byte)(4 + asdu.Length);
                                    frame[4] = 0x02; // N(R) = 1

                                    asdu.CopyTo(frame, 6);

                                    stream.Write(frame);
                                }
                            }

                            continue;
                        }

                        if (apdu[0] == 0x07)
                        {
                            stream.Write(new byte[] { 0x68, 4, 0x0B, 0, 0, 0 });

                            closeAt = DateTime.UtcNow + drop;
                        }
                        else if (apdu[0] == 0x43)
                        {
                            stream.Write(new byte[] { 0x68, 4, 0x83, 0, 0, 0 });
                        }
                    }
                }
                catch
                {
                    // The client went away.
                }
            }
        }

        public void Dispose() => _listener.Stop();
    }
}
