using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;

namespace BetterTablet.Core
{
    /// <summary>
    /// Discord status ("Rich Presence") through Discord's local IPC pipe: no library, nothing sent over the network by
    /// us. Runs on its own low-priority thread, reconnects when Discord starts or restarts, and never blocks the caller.
    /// </summary>
    public sealed class DiscordPresence : IDisposable
    {
        /// <summary>The BetterTablet application on Discord's developer portal (its name is what "Playing …" shows).</summary>
        public const string ApplicationId = "1584991768800268472";

        public static bool Available => ApplicationId.Length > 0;

        private const int OpHandshake = 0, OpFrame = 1, OpClose = 2;
        private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(20);

        private readonly AutoResetEvent _wake = new(false);
        private readonly Thread _thread;
        private readonly long _startUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        private readonly object _gate = new();
        private string _details, _state;
        private long _since;
        private bool _dirty = true, _enabled, _running = true;
        private NamedPipeClientStream _pipe;

        public DiscordPresence()
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "BetterTablet Discord", Priority = ThreadPriority.BelowNormal };
            _thread.Start();
        }

        /// <summary>Show (or with <paramref name="enabled"/> false, clear) the status. Cheap: only changes are sent.</summary>
        /// <param name="since">Start of the elapsed-time counter (unix seconds); 0 = since BetterTablet started.</param>
        public void Update(bool enabled, string details, string state, long since = 0)
        {
            lock (_gate)
            {
                if (enabled == _enabled && details == _details && state == _state && since == _since) return;
                _enabled = enabled;
                _details = details;
                _state = state;
                _since = since;
                _dirty = true;
            }
            _wake.Set();
        }

        private void Run()
        {
            while (_running)
            {
                bool enabled, dirty;
                string details, state;
                long since;
                lock (_gate)
                {
                    enabled = _enabled; details = _details; state = _state; since = _since; dirty = _dirty;
                    _dirty = false;
                }

                try
                {
                    if (!enabled)
                    {
                        Disconnect(); // closing the pipe clears our status in Discord
                    }
                    else if (_pipe == null)
                    {
                        if (Connect()) dirty = true;
                        else { _wake.WaitOne(RetryDelay); lock (_gate) _dirty = true; continue; }
                    }
                    if (enabled && dirty) SetActivity(details, state, since > 0 ? since : _startUnix);
                }
                catch (Exception)
                {
                    // Discord closed or restarted: try again a little later.
                    Disconnect();
                    lock (_gate) _dirty = true;
                    _wake.WaitOne(RetryDelay);
                    continue;
                }
                _wake.WaitOne();
            }
            Disconnect();
        }

        private bool Connect()
        {
            if (!Available) return false;
            for (int i = 0; i < 10; i++)
            {
                var pipe = new NamedPipeClientStream(".", "discord-ipc-" + i, PipeDirection.InOut);
                try
                {
                    pipe.Connect(100);
                    Write(pipe, OpHandshake, new JsonObject { ["v"] = 1, ["client_id"] = ApplicationId });
                    var (op, ready) = Read(pipe);
                    if (op == OpFrame && ready?["evt"]?.GetValue<string>() == "READY")
                    {
                        Log.Write("已連上 Discord，顯示狀態中");
                        _pipe = pipe;
                        return true;
                    }
                    Log.Write("Discord 拒絕連線：" + ready?["message"]);
                }
                catch (Exception)
                {
                    // no Discord on this pipe number
                }
                pipe.Dispose();
            }
            return false;
        }

        private void SetActivity(string details, string state, long since)
        {
            var activity = new JsonObject
            {
                ["details"] = Clip(details),
                ["timestamps"] = new JsonObject { ["start"] = since },
                ["buttons"] = new JsonArray(new JsonObject
                {
                    ["label"] = "下載 BetterTablet",
                    ["url"] = "https://github.com/DanielYut/BetterTablet",
                }),
            };
            if (!string.IsNullOrEmpty(state)) activity["state"] = Clip(state);
            Write(_pipe, OpFrame, new JsonObject
            {
                ["cmd"] = "SET_ACTIVITY",
                ["args"] = new JsonObject { ["pid"] = Environment.ProcessId, ["activity"] = activity },
                ["nonce"] = Guid.NewGuid().ToString(),
            });
            var (op, reply) = Read(_pipe);
            if (op == OpClose) throw new IOException("Discord closed the connection");
            if (reply?["evt"]?.GetValue<string>() == "ERROR")
                Log.Write("Discord 狀態設定失敗：" + reply["data"]?["message"]);
        }

        /// <summary>Discord wants 2–128 characters.</summary>
        private static string Clip(string s)
        {
            s ??= "";
            if (s.Length > 128) s = s[..128];
            return s.Length < 2 ? s.PadRight(2) : s;
        }

        private static void Write(Stream pipe, int op, JsonObject payload)
        {
            byte[] json = Encoding.UTF8.GetBytes(payload.ToJsonString());
            var frame = new byte[8 + json.Length];
            BinaryPrimitives.WriteInt32LittleEndian(frame, op);
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), json.Length);
            json.CopyTo(frame, 8);
            pipe.Write(frame);
            pipe.Flush();
        }

        private static (int Op, JsonNode Payload) Read(Stream pipe)
        {
            Span<byte> header = stackalloc byte[8];
            pipe.ReadExactly(header);
            int op = BinaryPrimitives.ReadInt32LittleEndian(header);
            int length = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
            if (length < 0 || length > 1 << 20) throw new IOException("bad Discord frame");
            var body = new byte[length];
            pipe.ReadExactly(body);
            return (op, JsonNode.Parse(body));
        }

        private void Disconnect()
        {
            _pipe?.Dispose();
            _pipe = null;
        }

        public void Dispose()
        {
            _running = false;
            _wake.Set();
            _thread.Join(500);
        }
    }
}
