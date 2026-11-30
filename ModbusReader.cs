using System;
using System.Net.Sockets;
using System.Threading;

using NModbus;

namespace HilAutomationSuite
{
    public class ModbusReader
    {
        private static readonly TimeSpan ConnectTimeout =
            TimeSpan.FromSeconds(5);

        private static readonly TimeSpan ReconnectDelay =
            TimeSpan.FromSeconds(2);

        // A meter that stops answering without closing the socket
        // would otherwise block the read forever.
        private const int ReadTimeoutMs = 2000;

        private readonly string _ip;
        private readonly int _port;
        private readonly byte _slaveId;
        private readonly ushort _registerAddress;

        private readonly SimulationData _data;

        // Set by Stop() to end the waits between reads and retries.
        private readonly ManualResetEventSlim _stopSignal = new();

        private volatile bool _running;
        private volatile bool _connected;
        private Thread? _thread;

        // Closed by Stop() to abort a pending connect or read.
        private volatile TcpClient? _client;

        // Set while the connection is down after a failed connect or
        // a lost link. The reader keeps retrying until Stop().
        private volatile bool _failed;

        // Written by the reader thread, read by the UI.
        private DateTime _nextRetryTime;

        public bool IsConnected => _connected;
        public bool HasFailed => _failed;
        public DateTime NextRetryTime => _nextRetryTime;

        public ModbusReader(
            string ip,
            int port,
            byte slaveId,
            ushort registerAddress,
            SimulationData data)
        {
            _ip = ip;
            _port = port;
            _slaveId = slaveId;
            _registerAddress = registerAddress;
            _data = data;
        }

        public void Start()
        {
            if (_running)
                return;

            _running = true;

            _thread = new Thread(ReadLoop)
            {
                IsBackground = true,
                Name = "Modbus Reader"
            };

            _thread.Start();
        }

        public void Stop()
        {
            _running = false;

            _stopSignal.Set();

            _client?.Close();

            if (_thread != null && _thread.IsAlive)
            {
                _thread.Join(1000);
            }
        }

        private void ReadLoop()
        {
            string? lastConnectError = null;

            while (_running)
            {
                try
                {
                    ReadUntilConnectionLost();
                }
                catch (Exception ex)
                {
                    if (!_running)
                        break;

                    bool wasConnected = _connected;

                    string message = wasConnected
                        ? $"Modbus connection lost: {ex.Message}."
                        : $"Modbus connect failed: {ex.Message}.";

                    // Retries run every 2 s, so a device that stays
                    // down only logs its first failure as an error.
                    if (wasConnected || ex.Message != lastConnectError)
                    {
                        Log.Error(
                            $"{message} Retrying every " +
                            $"{ReconnectDelay.TotalSeconds:F0} s.");
                    }
                    else
                    {
                        Log.Debug(message);
                    }

                    lastConnectError = wasConnected ? null : ex.Message;

                    _failed = true;
                }
                finally
                {
                    _connected = false;

                    _client?.Close();
                    _client = null;
                }

                _nextRetryTime = DateTime.Now + ReconnectDelay;

                _stopSignal.Wait(ReconnectDelay);
            }
        }

        // Returns only by throwing, or once Stop() was called.
        private void ReadUntilConnectionLost()
        {
            var client = new TcpClient();

            _client = client;

            string connecting =
                $"Connecting to Modbus device {_ip}:{_port}...";

            if (_failed)
                Log.Debug(connecting);
            else
                Log.Info(connecting);

            using (var timeout = new CancellationTokenSource(ConnectTimeout))
            {
                try
                {
                    client.ConnectAsync(_ip, _port, timeout.Token)
                        .AsTask()
                        .GetAwaiter()
                        .GetResult();
                }
                catch (OperationCanceledException)
                {
                    throw new TimeoutException(
                        $"no answer within {ConnectTimeout.TotalSeconds:F0} s");
                }
            }

            Log.Info("Modbus connection established.");

            _connected = true;
            _failed = false;

            var factory = new ModbusFactory();
            var master = factory.CreateMaster(client);

            master.Transport.ReadTimeout = ReadTimeoutMs;
            master.Transport.WriteTimeout = ReadTimeoutMs;

            // A failed read reconnects instead of retrying on a socket
            // that is probably dead.
            master.Transport.Retries = 0;

            string? lastSlaveError = null;

            while (_running)
            {
                try
                {
                    ushort[] registers =
                        master.ReadHoldingRegisters(
                            _slaveId,
                            _registerAddress,
                            2);

                    // ActivePower is I32, high word first
                    int rawValue =
                        unchecked((int)(
                            ((uint)registers[0] << 16) |
                            registers[1]));

                    // Gain 1000 -> kW
                    double activePowerKw =
                        rawValue / 1000.0;

                    _data.AddOutput(activePowerKw);

                    if (lastSlaveError != null)
                    {
                        Log.Info("Modbus reads recovered.");
                        lastSlaveError = null;
                    }
                }
                catch (SlaveException ex)
                {
                    // The device answered with an error, so the link is
                    // fine. Reads run 4x per second, so only log when
                    // the error changes.
                    if (ex.Message != lastSlaveError)
                    {
                        Log.Warning(
                            $"Modbus read error: {ex.Message}");

                        lastSlaveError = ex.Message;
                    }
                }

                _stopSignal.Wait(250);
            }
        }
    }
}
