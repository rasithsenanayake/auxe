using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

public sealed class ChromeSource
{
    public int Id { get; set; }
    public string Name { get; set; }
    public bool Standalone { get; set; }
    public bool Enabled { get; set; }
    public bool WindowsPlayback { get; set; }
    public bool ConfirmPlayback { get; set; }
    public string Status { get; set; }
    public string Selected { get; set; }
    internal ChromeBridge.Connection Connection;
    public List<ChromeDevice> Devices { get; set; }
    internal List<Output> Outputs
    {
        get
        {
            var outputs = new List<Output> { new Output { Name = "Chrome default" } };
            if (Devices != null) outputs.AddRange(Devices.Where(device => !string.IsNullOrEmpty(device.Id))
                .Select(device => new Output { Id = device.Id, Name = device.Name }));
            return outputs;
        }
    }

    internal string Signature()
    {
        return Id + ":" + Name + ":" + Standalone + ":" + Enabled + ":" + WindowsPlayback + ":" + Status + ":" + Selected +
            string.Join(",", Outputs.Select(output => output.Id + output.Name));
    }
}

public sealed class ChromeDevice
{
    public string Id { get; set; }
    public string Name { get; set; }
}

sealed class ChromeBridge : IDisposable
{
    static readonly System.Security.Principal.SecurityIdentifier User = System.Security.Principal.WindowsIdentity.GetCurrent().User;
    static readonly string PipeName = "Auxe." + User.Value;
    const int Limit = 512 * 1024;
    readonly object gate = new object();
    readonly List<Connection> connections = new List<Connection>();
    NamedPipeServerStream listener;
    bool stopping;

    internal sealed class Connection
    {
        public NamedPipeServerStream Pipe;
        public List<ChromeSource> Sources = new List<ChromeSource>();
        public readonly object WriteLock = new object();
        public readonly Dictionary<int, Audio.TabPlayback> Playback = new Dictionary<int, Audio.TabPlayback>();
    }

    public sealed class AudioPacket
    {
        public int Id { get; set; }
        public string Pcm { get; set; }
        public bool Stop { get; set; }
        public string Output { get; set; }
    }

    public ChromeBridge()
    {
        new Thread(Listen) { IsBackground = true, Name = "Auxe Chrome listener" }.Start();
    }

    void Listen()
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new PipeAccessRule(User, PipeAccessRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
        while (true)
        {
            NamedPipeServerStream pipe;
            lock (gate)
            {
                if (stopping) return;
                pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 16, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, security);
                listener = pipe;
            }
            try { pipe.WaitForConnection(); }
            catch (IOException) { pipe.Dispose(); return; }
            catch (ObjectDisposedException) { return; }
            lock (gate)
            {
                listener = null;
                if (stopping) { pipe.Dispose(); return; }
                if (connections.Count >= 8) { pipe.Dispose(); continue; }
                var connection = new Connection { Pipe = pipe };
                connections.Add(connection);
                new Thread(() => Read(connection)) { IsBackground = true, Name = "Auxe Chrome connection" }.Start();
            }
        }
    }

    void Read(Connection connection)
    {
        var json = new JavaScriptSerializer { MaxJsonLength = Limit, RecursionLimit = 12 };
        try
        {
            byte[] bytes;
            while ((bytes = ReadFrame(connection.Pipe)) != null)
            {
                if (bytes[0] == '{')
                {
                    if (bytes.Length <= 5600) Play(connection, json.Deserialize<AudioPacket>(Encoding.UTF8.GetString(bytes)));
                    continue;
                }
                var sources = json.Deserialize<List<ChromeSource>>(Encoding.UTF8.GetString(bytes));
                if (sources == null || sources.Count > 256 || sources.Any(source => source == null ||
                    source.Id < 0 || string.IsNullOrWhiteSpace(source.Name) ||
                    (source.Devices != null && source.Devices.Any(device => device == null || string.IsNullOrWhiteSpace(device.Name))))) break;
                foreach (var source in sources) source.Connection = connection;
                lock (connection.WriteLock)
                    foreach (int id in connection.Playback.Keys.Where(id => !sources.Any(source =>
                        source.Id == id && source.Enabled && source.WindowsPlayback)).ToArray())
                        StopPlayback(connection, id);
                lock (gate) connection.Sources = sources;
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        finally
        {
            connection.Pipe.Dispose();
            lock (connection.WriteLock)
                foreach (int id in connection.Playback.Keys.ToArray()) StopPlayback(connection, id);
            lock (gate) connections.Remove(connection);
        }
    }

    static void Play(Connection connection, AudioPacket packet)
    {
        if (packet == null) return;
        if (packet.Stop)
        {
            lock (connection.WriteLock)
            {
                Audio.TabPlayback route;
                if (connection.Playback.TryGetValue(packet.Id, out route) && route.OutputId == packet.Output)
                    StopPlayback(connection, packet.Id);
            }
            return;
        }
        if (string.IsNullOrEmpty(packet.Pcm)) return;
        byte[] pcm;
        try { pcm = Convert.FromBase64String(packet.Pcm); }
        catch (FormatException) { return; }
        if (pcm.Length != 4096) return; // 1024 stereo PCM frames.
        lock (connection.WriteLock)
        {
            Audio.TabPlayback playback;
            if (!connection.Playback.TryGetValue(packet.Id, out playback)) return;
            try
            {
                if (playback.Write(pcm) && connection.Sources.Any(source => source.Id == packet.Id && source.ConfirmPlayback))
                    SendRoute(connection, packet.Id, playback.OutputId, false, playing: true);
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                StopPlayback(connection, packet.Id);
                SendRoute(connection, packet.Id, null, false, "Output disconnected. Using Chrome default.");
            }
        }
    }

    static void StopPlayback(Connection connection, int id)
    {
        Audio.TabPlayback playback;
        if (!connection.Playback.TryGetValue(id, out playback)) return;
        connection.Playback.Remove(id);
        playback.Dispose();
    }

    static void SendRoute(Connection connection, int id, string output, bool openDeviceAccess, string status = null, bool playing = false)
    {
        var json = new JavaScriptSerializer().Serialize(new { Id = id, Output = output, OpenDeviceAccess = openDeviceAccess, Status = status, Playing = playing });
        WriteFrame(connection.Pipe, Encoding.UTF8.GetBytes(json));
    }

    public List<ChromeSource> Sources()
    {
        lock (gate) return connections.SelectMany(connection => connection.Sources).ToList();
    }

    public System.Threading.Tasks.Task Route(ChromeSource source, string output, bool openDeviceAccess = false)
    {
        return System.Threading.Tasks.Task.Run(() =>
        {
            var connection = source.Connection;
            try
            {
                lock (connection.WriteLock)
                {
                    Audio.TabPlayback next = null;
                    try
                    {
                        if (source.WindowsPlayback && output != null)
                            next = new Audio.TabPlayback(output);
                        SendRoute(connection, source.Id, output, openDeviceAccess);
                        StopPlayback(connection, source.Id);
                        if (next != null)
                        {
                            connection.Playback.Add(source.Id, next);
                            next = null;
                        }
                    }
                    finally { if (next != null) next.Dispose(); }
                }
            }
            catch (ObjectDisposedException error) { throw new IOException("Chrome disconnected.", error); }
        });
    }

    public static void RunHost()
    {
        using (var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            try { pipe.Connect(500); }
            catch (TimeoutException) { return; }
            catch (IOException) { return; }
            var input = Console.OpenStandardInput();
            var output = Console.OpenStandardOutput();
            var reader = new Thread(() => { Forward(pipe, output); Environment.Exit(0); }) { IsBackground = true };
            reader.Start();
            Forward(input, pipe);
        }
    }

    static void Forward(Stream input, Stream output)
    {
        try
        {
            byte[] frame;
            while ((frame = ReadFrame(input)) != null) WriteFrame(output, frame);
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    static byte[] ReadFrame(Stream input)
    {
        var header = new byte[4];
        if (!ReadAll(input, header)) return null;
        int length = BitConverter.ToInt32(header, 0);
        if (length < 1 || length > Limit) throw new IOException("Invalid message length.");
        var data = new byte[length];
        return ReadAll(input, data) ? data : null;
    }

    static bool ReadAll(Stream input, byte[] data)
    {
        for (int offset = 0; offset < data.Length;)
        {
            int count = input.Read(data, offset, data.Length - offset);
            if (count == 0) return false;
            offset += count;
        }
        return true;
    }

    static void WriteFrame(Stream output, byte[] data)
    {
        output.Write(BitConverter.GetBytes(data.Length), 0, 4);
        output.Write(data, 0, data.Length);
        output.Flush();
    }

    public void Dispose()
    {
        lock (gate)
        {
            stopping = true;
            if (listener != null) listener.Dispose();
            foreach (var connection in connections) connection.Pipe.Dispose();
        }
    }
}
