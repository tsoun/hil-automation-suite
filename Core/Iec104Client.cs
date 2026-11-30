using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;

namespace HilAutomationSuite
{
    public class Iec104Client
    {
        private const byte START_BYTE = 0x68;
        private const byte TYPE_C_SE_NC_1 = 50;
        private const byte COT_ACTIVATION = 6;

        private readonly string _ip;
        private readonly int _port;
        private readonly ushort _commonAddress;
        private readonly uint _informationObjectAddress;

        private readonly SimulationData _data;

        private readonly ISetpointSource _setpoints;

        private readonly TimeSpan _testFrPeriod;
        private readonly TimeSpan _connectTimeout;

        private readonly TimeSpan _reconnectPeriod =
            TimeSpan.FromSeconds(5);

        // Written by the setpoint thread, read by the UI.
        private DateTime _nextSendTime;
        private volatile bool _lastConnectFailed;
        private volatile bool _isFinished;

        public DateTime NextSendTime => _nextSendTime;
        public bool LastConnectFailed => _lastConnectFailed;

        // True once a scenario has run out of steps. The last
        // setpoint stays in effect and is no longer re-sent.
        public bool IsFinished => _isFinished;

        private TcpClient? _client;
        private NetworkStream? _stream;

        private Thread? _receiveThread;
        private Thread? _keepAliveThread;
        private Thread? _sendSetpointThread;

        private volatile bool _running;
        private volatile bool _linkActive;

        private ushort _sendSeq;
        private ushort _recvSeq;

        private readonly object _seqLock = new();
        private readonly object _streamLock = new();

        // -------------------------------------------------------------
        // Confirmation of the setpoints (ACT_CON)
        // -------------------------------------------------------------

        // A peer that accepts C_SE_NC_1 answers with the same ASDU and
        // cause 7 (activation confirmation), with the P/N bit set when it
        // refuses. Without this check "sent" only means that the socket
        // write worked.
        public static readonly TimeSpan ConfirmationTimeout =
            TimeSpan.FromSeconds(2);

        private const byte COT_ACTIVATION_CON = 7;
        private const byte COT_ACTIVATION_TERM = 10;
        private const byte COT_NEGATIVE = 0x40;

        // The setpoint that waits for its confirmation. Set by the
        // setpoint thread, resolved by the receive thread or by the
        // timeout check of the setpoint thread.
        private readonly object _confirmLock = new();
        private PendingSetpoint? _pending;

        private sealed record PendingSetpoint(double ValueMw, DateTime SentAt);

        private int _confirmed;
        private int _rejected;
        private int _unconfirmed;
        private volatile SetpointConfirmation _lastConfirmation;

        public int SetpointsConfirmed => _confirmed;
        public int SetpointsRejected => _rejected;
        public int SetpointsUnconfirmed => _unconfirmed;

        // Of the last setpoint sent.
        public SetpointConfirmation LastConfirmation => _lastConfirmation;

        public event Action<double>? SetpointSent;
        public event Action<byte[]>? IFrameReceived;
        public event Action? Connected;
        public event Action? Disconnected;

        public bool IsConnected =>
            _client?.Connected == true && _linkActive;

        public Iec104Client(
            string ip,
            int port,
            ushort commonAddress,
            uint informationObjectAddress,
            SimulationData data,
            ISetpointSource setpoints,
            TimeSpan? testFrPeriod = null,
            TimeSpan? connectTimeout = null)
        {
            _ip = ip;
            _port = port;
            _commonAddress = commonAddress;
            _informationObjectAddress = informationObjectAddress;

            _data = data;

            // Setpoint values are in MW.
            _setpoints = setpoints;

            _testFrPeriod =
                testFrPeriod ?? TimeSpan.FromSeconds(20);

            _connectTimeout =
                connectTimeout ?? TimeSpan.FromSeconds(10);
        }

        public void Start()
        {
            if (_running)
                return;

            _running = true;

            // The connection itself is opened (and re-opened after
            // a drop) by SendSetpointLoop, so Start() never blocks
            // the UI thread.
            _keepAliveThread = new Thread(KeepAliveLoop)
            {
                IsBackground = true,
                Name = "IEC-104 KeepAlive"
            };

            _sendSetpointThread = new Thread(SendSetpointLoop)
            {
                IsBackground = true,
                Name = "IEC-104 Setpoint"
            };

            _keepAliveThread.Start();
            _sendSetpointThread.Start();
        }

        private void Reconnect()
        {
            // Make sure the previous receive thread has exited
            // before starting a new one, otherwise its finally
            // block could clear _linkActive on the new link.
            CloseConnection();

            _receiveThread?.Join(1000);

            Connect();
            StartDataTransfer();

            _receiveThread = new Thread(ReceiveLoop)
            {
                IsBackground = true,
                Name = "IEC-104 Receive"
            };

            _receiveThread.Start();
        }

        public void Stop()
        {
            _running = false;
            _linkActive = false;

            CheckConfirmationTimeout();

            try
            {
                if (_stream != null)
                {
                    SendUFrame(0x01); // STOPDT_ACT
                }
            }
            catch
            {
                // Ignore shutdown errors.
            }

            CloseConnection();

            Disconnected?.Invoke();
        }

        public void SendSetpoint(double value)
        {
            if (!_running || !_linkActive)
            {
                Log.Warning(
                    "IEC-104 is not connected.");

                return;
            }

            try
            {
                // -----------------------------------------
                // value is in MW.
                // This is what the simulator expects.
                // -----------------------------------------
                SendTrackedSetpoint(value);

                // -----------------------------------------
                // Convert MW -> kW ONLY for display.
                // -----------------------------------------
                double displayValue =
                    value * 1000.0;

                _data.AddSetpoint(
                    displayValue);

                SetpointSent?.Invoke(
                    displayValue);

                Log.Info(
                    $"Setpoint sent: {value:F4} MW " +
                    $"({displayValue:F1} kW)");
            }
            catch (Exception ex)
            {
                Log.Error(
                    $"IEC-104 setpoint error: {ex.Message}");
            }
        }

        private void Connect()
        {
            Log.Debug(
                $"Connecting to IEC-104 {_ip}:{_port}...");

            _client = new TcpClient();

            IAsyncResult result =
                _client.BeginConnect(
                    _ip,
                    _port,
                    null,
                    null);

            bool connected =
                result.AsyncWaitHandle.WaitOne(
                    _connectTimeout);

            if (!connected)
            {
                _client.Close();

                throw new TimeoutException(
                    "IEC-104 connection timed out.");
            }

            _client.EndConnect(result);

            _stream = _client.GetStream();

            _sendSeq = 0;
            _recvSeq = 0;

            Log.Debug(
                "IEC-104 TCP connection established.");
        }

        private void StartDataTransfer()
        {
            Log.Debug(
                "Sending STARTDT_ACT...");

            SendUFrame(0x07); // STARTDT_ACT

            DateTime timeout =
                DateTime.Now.AddSeconds(5);

            while (DateTime.Now < timeout)
            {
                if (_stream == null)
                {
                    throw new IOException(
                        "IEC-104 stream is null.");
                }

                if (_stream.DataAvailable)
                {
                    byte[] apdu = ReadApdu();

                    HandleReceivedApdu(apdu);

                    if (_linkActive)
                    {
                        Log.Debug(
                            "IEC-104 data transfer started.");

                        return;
                    }
                }

                Thread.Sleep(50);
            }

            throw new TimeoutException(
                "Did not receive STARTDT_CON.");
        }

        private void ReceiveLoop()
        {
            try
            {
                while (_running)
                {
                    byte[] apdu = ReadApdu();

                    if (apdu.Length == 0)
                        continue;

                    HandleReceivedApdu(apdu);
                }
            }
            catch (Exception ex)
            {
                if (_running)
                {
                    Log.Debug(
                        $"IEC-104 link closed: {ex.Message}");
                }
            }
            finally
            {
                _linkActive = false;
            }
        }

        private void HandleReceivedApdu(
            byte[] apdu)
        {
            if (apdu.Length < 6)
                return;

            switch (ClassifyApdu(apdu))
            {
                case ApduType.U:
                    HandleUFrame(apdu);
                    break;

                case ApduType.S:
                    HandleSFrame(apdu);
                    break;

                case ApduType.I:
                    HandleIFrame(apdu);
                    break;
            }
        }

        private void HandleUFrame(
            byte[] apdu)
        {
            byte function = apdu[2];

            switch (function)
            {
                case 0x07: // STARTDT_ACT

                    Log.Debug(
                        "Received STARTDT_ACT.");

                    SendUFrame(0x0B); // STARTDT_CON

                    _linkActive = true;

                    Connected?.Invoke();

                    break;

                case 0x0B: // STARTDT_CON

                    Log.Debug(
                        "Received STARTDT_CON.");

                    _linkActive = true;

                    Connected?.Invoke();

                    break;

                case 0x13: // STOPDT_ACT

                    Log.Warning(
                        "Received STOPDT_ACT.");

                    SendUFrame(0x23); // STOPDT_CON

                    _linkActive = false;

                    break;

                case 0x23: // STOPDT_CON

                    Log.Debug(
                        "Received STOPDT_CON.");

                    _linkActive = false;

                    break;

                case 0x43: // TESTFR_ACT

                    Log.Debug(
                        "Received TESTFR_ACT.");

                    SendUFrame(0x83); // TESTFR_CON

                    break;

                case 0x83: // TESTFR_CON

                    Log.Debug(
                        "Received TESTFR_CON.");

                    break;
            }
        }

        private void HandleSFrame(
            byte[] apdu)
        {
            if (apdu.Length < 6)
                return;

            ushort receivedAck =
                ReadSequenceNumber(
                    apdu,
                    4);

            lock (_seqLock)
            {
                // Remote station acknowledges
                // our I-frames.
                _ = receivedAck;
            }
        }

        private void HandleIFrame(
            byte[] apdu)
        {
            if (apdu.Length < 8)
                return;

            ushort receivedSendSequence =
                ReadSequenceNumber(
                    apdu,
                    2);

            ushort receivedReceiveSequence =
                ReadSequenceNumber(
                    apdu,
                    4);

            lock (_seqLock)
            {
                _recvSeq =
                    (ushort)(
                        receivedSendSequence + 1);

                // Remote acknowledgment of
                // our transmitted frames.
                _ = receivedReceiveSequence;
            }

            // Send S-frame acknowledging
            // the received I-frame.
            SendSFrame();

            IFrameReceived?.Invoke(apdu);

            if (apdu.Length >= 9)
            {
                byte typeId = apdu[6];
                byte cot = apdu[8];

                Log.Debug(
                    $"Received IEC-104 I-frame. " +
                    $"Type ID = {typeId}, COT = {cot & 0x3F}" +
                    ((cot & COT_NEGATIVE) != 0 ? " (negative)" : ""));

                if (typeId == TYPE_C_SE_NC_1)
                    HandleSetpointAnswer(apdu);
            }
        }

        // The answer of the peer to a C_SE_NC_1: confirmation,
        // refusal or termination.
        private void HandleSetpointAnswer(
            byte[] apdu)
        {
            if (apdu.Length < 15)
                return;

            int cause = apdu[8] & 0x3F;
            bool negative = (apdu[8] & COT_NEGATIVE) != 0;

            ushort commonAddress =
                (ushort)(apdu[10] | (apdu[11] << 8));

            uint ioa =
                (uint)(apdu[12] | (apdu[13] << 8) | (apdu[14] << 16));

            if (commonAddress != _commonAddress ||
                ioa != _informationObjectAddress)
            {
                Log.Warning(
                    $"IEC-104 answer for CA {commonAddress}, IOA {ioa} " +
                    $"(cause {cause}), but the setpoint goes to CA " +
                    $"{_commonAddress}, IOA {_informationObjectAddress}. Ignored.");

                return;
            }

            if (cause == COT_ACTIVATION_TERM)
            {
                Log.Debug("IEC-104 setpoint: activation termination.");
                return;
            }

            // 7 is the confirmation; 44-47 (unknown type, cause, common
            // address or IOA) are refusals even without the P/N bit.
            bool refused = negative || cause >= 44;

            if (cause != COT_ACTIVATION_CON && !refused)
            {
                Log.Debug($"IEC-104 setpoint answer with cause {cause}.");
                return;
            }

            PendingSetpoint? pending;

            lock (_confirmLock)
            {
                pending = _pending;
                _pending = null;
            }

            if (pending == null)
            {
                Log.Warning(
                    $"IEC-104 {(refused ? "refusal" : "confirmation")} " +
                    $"(cause {cause}) for a setpoint that was not waiting " +
                    "for one, e.g. after the timeout.");

                return;
            }

            double ms = (DateTime.Now - pending.SentAt).TotalMilliseconds;

            if (refused)
            {
                Interlocked.Increment(ref _rejected);
                _lastConfirmation = SetpointConfirmation.Rejected;

                Log.Error(
                    $"Setpoint {pending.ValueMw:F4} MW REJECTED by the " +
                    $"IEC-104 peer ({CauseName(cause)}" +
                    (negative ? ", negative confirmation" : "") +
                    $", after {ms:F0} ms).");
            }
            else
            {
                Interlocked.Increment(ref _confirmed);
                _lastConfirmation = SetpointConfirmation.Confirmed;

                Log.Info(
                    $"Setpoint {pending.ValueMw:F4} MW confirmed by the " +
                    $"IEC-104 peer (ACT_CON after {ms:F0} ms).");
            }
        }

        private static string CauseName(int cause) =>
            cause switch
            {
                7 => "cause 7, activation confirmation",
                44 => "cause 44, unknown type",
                45 => "cause 45, unknown cause of transmission",
                46 => "cause 46, unknown common address",
                47 => "cause 47, unknown IOA",
                _ => $"cause {cause}"
            };

        // Sends the setpoint and starts waiting for its confirmation. The
        // wait starts before the write, so a fast answer is not missed.
        private void SendTrackedSetpoint(
            double valueMw)
        {
            CheckConfirmationTimeout();

            var pending = new PendingSetpoint(valueMw, DateTime.Now);

            lock (_confirmLock)
                _pending = pending;

            _lastConfirmation = SetpointConfirmation.Pending;

            try
            {
                SendCSeNc1(valueMw);
            }
            catch
            {
                lock (_confirmLock)
                {
                    if (_pending == pending)
                        _pending = null;
                }

                _lastConfirmation = SetpointConfirmation.None;

                throw;
            }
        }

        // A setpoint whose confirmation did not come in time. Called by
        // the setpoint thread on every pass and by Stop().
        private void CheckConfirmationTimeout()
        {
            PendingSetpoint? expired = null;

            lock (_confirmLock)
            {
                if (_pending != null &&
                    DateTime.Now - _pending.SentAt >= ConfirmationTimeout)
                {
                    expired = _pending;
                    _pending = null;
                }
            }

            if (expired == null)
                return;

            Interlocked.Increment(ref _unconfirmed);
            _lastConfirmation = SetpointConfirmation.NoAnswer;

            Log.Warning(
                $"Setpoint {expired.ValueMw:F4} MW: no confirmation " +
                $"(ACT_CON) from the IEC-104 peer within " +
                $"{ConfirmationTimeout.TotalSeconds:0} s. It may not have " +
                "been applied.");
        }

        private void KeepAliveLoop()
        {
            while (_running)
            {
                Thread.Sleep(_testFrPeriod);

                if (!_running || !_linkActive)
                    continue;

                try
                {
                    SendUFrame(0x43); // TESTFR_ACT

                    Log.Debug(
                        "Sent TESTFR_ACT.");
                }
                catch (Exception ex)
                {
                    Log.Warning(
                        $"IEC-104 keep-alive error: " +
                        $"{ex.Message}");
                }
            }
        }

        private void SendSetpointLoop()
        {
            DateTime nextSendTime =
                DateTime.Now;

            // Taken from _setpoints but not sent yet. Kept across
            // failed connects so no step of a scenario is skipped.
            SetpointStep? pendingStep = null;

            while (_running)
            {
                try
                {
                    DateTime now =
                        DateTime.Now;

                    CheckConfirmationTimeout();

                    _nextSendTime = nextSendTime;

                    // =================================================
                    // SEND
                    // Send the next setpoint from _setpoints and hold
                    // it for that step's Hold time.
                    //
                    // The simulator closes every connection ~0.5 s
                    // after STARTDT, so the link is (re)opened on
                    // demand right before each setpoint instead of
                    // being kept up in the background.
                    //
                    // The value sent to the simulator is in MW.
                    // =================================================
                    if (!_isFinished && now >= nextSendTime)
                    {
                        pendingStep ??= _setpoints.Next();

                        if (pendingStep is not SetpointStep step)
                        {
                            _isFinished = true;

                            Log.Info(
                                "Setpoint scenario finished. The last " +
                                "setpoint stays in effect.");
                        }
                        else
                        {
                            if (!_linkActive)
                            {
                                try
                                {
                                    Reconnect();

                                    _lastConnectFailed = false;
                                }
                                catch (Exception ex)
                                {
                                    Log.Error(
                                        $"IEC-104 connect failed: " +
                                        $"{ex.Message}. Retrying in " +
                                        $"{_reconnectPeriod.TotalSeconds:F0} s.");

                                    CloseConnection();

                                    _lastConnectFailed = true;

                                    // The setpoint is still due, so only
                                    // the retry is delayed, not the schedule.
                                    nextSendTime =
                                        now + _reconnectPeriod;

                                    continue;
                                }
                            }

                            // _running is re-checked because a reconnect
                            // can finish after Stop() was pressed.
                            if (_running && _linkActive)
                            {
                                double value =
                                    step.ValueMw;

                                // Send to simulator in MW.
                                SendTrackedSetpoint(value);

                                pendingStep = null;

                                // Convert ONLY for display:
                                // MW -> kW.
                                double displayValue =
                                    value * 1000.0;

                                // Stamped right after the send, so the
                                // step time in the data is exact.
                                _data.AddSetpoint(
                                    displayValue);

                                SetpointSent?.Invoke(
                                    displayValue);

                                string progress =
                                    _setpoints.Progress;

                                Log.Info(
                                    $"Setpoint sent: {value:F4} MW " +
                                    $"({displayValue:F1} kW)" +
                                    (progress.Length > 0 ? $" — {progress}" : ""));

                                // Only advance the schedule once a setpoint
                                // has actually gone out. The hold counts
                                // from the actual send time, not from
                                // "now", which was before the reconnect.
                                nextSendTime =
                                    DateTime.Now + step.Hold;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(
                        $"IEC-104 setpoint loop error: " +
                        $"{ex.Message}");
                }

                // Small sleep so the thread does not
                // continuously consume CPU.
                Thread.Sleep(10);
            }
        }

        private void SendCSeNc1(
            double value)
        {
            byte[] asdu =
                BuildCSeNc1Asdu(value);

            SendIFrame(asdu);
        }

        private byte[] BuildCSeNc1Asdu(
            double value)
        {
            // C_SE_NC_1:
            //
            // Type ID       : 1 byte
            // VSQ            : 1 byte
            // COT            : 2 bytes
            // Common Address : 2 bytes
            // IOA            : 3 bytes
            // Float32        : 4 bytes
            // QOS            : 1 byte
            //
            // Total = 14 bytes

            byte[] asdu =
                new byte[14];

            int index = 0;

            // Type Identification
            asdu[index++] =
                TYPE_C_SE_NC_1;

            // VSQ
            asdu[index++] =
                0x01;

            // Cause of Transmission = 6
            // Activation
            asdu[index++] =
                COT_ACTIVATION;

            asdu[index++] =
                0x00;

            // Common Address
            asdu[index++] =
                (byte)(
                    _commonAddress & 0xFF);

            asdu[index++] =
                (byte)(
                    (_commonAddress >> 8) & 0xFF);

            // Information Object Address
            // 3 bytes
            asdu[index++] =
                (byte)(
                    _informationObjectAddress & 0xFF);

            asdu[index++] =
                (byte)(
                    (_informationObjectAddress >> 8) & 0xFF);

            asdu[index++] =
                (byte)(
                    (_informationObjectAddress >> 16) & 0xFF);

            // IEEE-754 Float32, little endian.
            // C_SE_NC_1 only carries a 32-bit float on the wire,
            // so the MW double is narrowed here and nowhere else.
            byte[] floatBytes =
                BitConverter.GetBytes((float)value);

            Array.Copy(
                floatBytes,
                0,
                asdu,
                index,
                4);

            index += 4;

            // QOS
            asdu[index] =
                0x00;

            return asdu;
        }

        private void SendIFrame(
            byte[] asdu)
        {
            if (_stream == null)
            {
                throw new IOException(
                    "IEC-104 stream is not connected.");
            }

            ushort sendSequence;
            ushort receiveSequence;

            lock (_seqLock)
            {
                sendSequence =
                    _sendSeq;

                receiveSequence =
                    _recvSeq;
            }

            byte[] apdu =
                BuildApdu(
                    sendSequence,
                    receiveSequence,
                    asdu);

            WriteApdu(apdu);

            lock (_seqLock)
            {
                _sendSeq++;
            }
        }

        private void SendSFrame()
        {
            ushort receiveSequence;

            lock (_seqLock)
            {
                receiveSequence =
                    _recvSeq;
            }

            byte[] apdu =
                new byte[6];

            apdu[0] =
                START_BYTE;

            apdu[1] =
                4;

            // S-frame control field
            apdu[2] =
                0x01;

            apdu[3] =
                0x00;

            ushort sequence =
                (ushort)(
                    receiveSequence << 1);

            apdu[4] =
                (byte)(
                    sequence & 0xFF);

            apdu[5] =
                (byte)(
                    (sequence >> 8) & 0xFF);

            WriteApdu(apdu);
        }

        private void SendUFrame(
            byte function)
        {
            if (_stream == null)
                return;

            byte[] apdu =
                new byte[6];

            apdu[0] =
                START_BYTE;

            apdu[1] =
                4;

            apdu[2] =
                function;

            apdu[3] =
                0x00;

            apdu[4] =
                0x00;

            apdu[5] =
                0x00;

            WriteApdu(apdu);
        }

        private static byte[] BuildApdu(
            ushort sendSequence,
            ushort receiveSequence,
            byte[] asdu)
        {
            int length =
                4 + asdu.Length;

            byte[] apdu =
                new byte[2 + length];

            apdu[0] =
                START_BYTE;

            apdu[1] =
                (byte)length;

            ushort ns =
                (ushort)(
                    sendSequence << 1);

            ushort nr =
                (ushort)(
                    receiveSequence << 1);

            apdu[2] =
                (byte)(
                    ns & 0xFF);

            apdu[3] =
                (byte)(
                    (ns >> 8) & 0xFF);

            apdu[4] =
                (byte)(
                    nr & 0xFF);

            apdu[5] =
                (byte)(
                    (nr >> 8) & 0xFF);

            Array.Copy(
                asdu,
                0,
                apdu,
                6,
                asdu.Length);

            return apdu;
        }

        private void WriteApdu(
            byte[] apdu)
        {
            if (_stream == null)
            {
                throw new IOException(
                    "IEC-104 stream is not connected.");
            }

            lock (_streamLock)
            {
                _stream.Write(
                    apdu,
                    0,
                    apdu.Length);

                _stream.Flush();
            }
        }

        private byte[] ReadApdu()
        {
            if (_stream == null)
            {
                throw new IOException(
                    "IEC-104 stream is not connected.");
            }

            byte[] header =
                new byte[2];

            ReadExact(
                _stream,
                header,
                0,
                2);

            if (header[0] != START_BYTE)
            {
                throw new IOException(
                    $"Invalid IEC-104 start byte: " +
                    $"0x{header[0]:X2}");
            }

            int length =
                header[1];

            if (length < 4 ||
                length > 253)
            {
                throw new IOException(
                    $"Invalid IEC-104 APDU length: " +
                    $"{length}");
            }

            byte[] apdu =
                new byte[length + 2];

            apdu[0] =
                header[0];

            apdu[1] =
                header[1];

            ReadExact(
                _stream,
                apdu,
                2,
                length);

            return apdu;
        }

        private static void ReadExact(
            Stream stream,
            byte[] buffer,
            int offset,
            int count)
        {
            int totalRead = 0;

            while (totalRead < count)
            {
                int read =
                    stream.Read(
                        buffer,
                        offset + totalRead,
                        count - totalRead);

                if (read == 0)
                {
                    throw new IOException(
                        "IEC-104 connection closed.");
                }

                totalRead += read;
            }
        }

        private static ApduType ClassifyApdu(
            byte[] apdu)
        {
            if (apdu.Length < 6)
            {
                throw new IOException(
                    "Invalid IEC-104 APDU.");
            }

            byte c0 =
                apdu[2];

            // I-frame: bit 0 = 0
            if ((c0 & 0x01) == 0)
                return ApduType.I;

            // S-frame: bits 1.. = 01
            if ((c0 & 0x03) == 0x01)
                return ApduType.S;

            // U-frame: bits 1.. = 11
            return ApduType.U;
        }

        private static ushort ReadSequenceNumber(
            byte[] apdu,
            int offset)
        {
            ushort value =
                (ushort)(
                    apdu[offset] |
                    (apdu[offset + 1] << 8));

            return (ushort)(
                (value >> 1) &
                0x7FFF);
        }

        private void CloseConnection()
        {
            try
            {
                _stream?.Close();
            }
            catch
            {
                // Ignore.
            }

            try
            {
                _client?.Close();
            }
            catch
            {
                // Ignore.
            }

            _stream = null;
            _client = null;
        }

        private enum ApduType
        {
            I,
            S,
            U
        }
    }

    public enum SetpointConfirmation
    {
        // Nothing sent yet.
        None,

        // Sent, waiting for the answer.
        Pending,

        // ACT_CON received.
        Confirmed,

        // Negative confirmation, or cause 44-47.
        Rejected,

        // No answer within Iec104Client.ConfirmationTimeout.
        NoAnswer
    }
}
