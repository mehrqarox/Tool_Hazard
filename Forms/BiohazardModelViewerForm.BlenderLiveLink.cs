using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Buffers.Binary;

namespace Tool_Hazard.Forms;

public sealed partial class BiohazardModelViewerForm
{
    private BlenderLiveLinkServer? _blenderLiveLink;

    private sealed record BlenderLiveLinkConfig(
        [property: JsonPropertyName("host")] string Host,
        [property: JsonPropertyName("port")] int Port,
        [property: JsonPropertyName("protocol")] string Protocol);

    private sealed record BlenderLiveLinkStatus(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("connected")] bool Connected,
        [property: JsonPropertyName("live")] bool Live,
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("port")] int Port,
        [property: JsonPropertyName("message")] string? Message = null);

    private sealed class BlenderLiveLinkServer : IDisposable
    {
        private readonly Func<string, string?> _request;
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _dispose = new();
        private readonly HashSet<TcpClient> _clients = new();
        private readonly object _sync = new();
        private readonly JsonSerializerOptions _json = new()
        {
            PropertyNameCaseInsensitive = true,
            MaxDepth = 16
        };
        private Task? _acceptTask;

        public int Port { get; }

        public BlenderLiveLinkServer(int port, Func<string, string?> request)
        {
            _request = request;
            Port = port;
            _listener = new TcpListener(IPAddress.Loopback, port);
        }

        public bool Start()
        {
            try
            {
                _listener.Start();
                _acceptTask = AcceptLoopAsync(_dispose.Token);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private async Task AcceptLoopAsync(CancellationToken cancel)
        {
            while (!cancel.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(cancel); }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                lock (_sync) _clients.Add(client);
                _ = HandleClientAsync(client, cancel);
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken cancel)
        {
            try
            {
                await using NetworkStream stream = client.GetStream();
                var framing = new byte[4];
                while (!cancel.IsCancellationRequested)
                {
                    if (!await ReadExactlyAsync(stream, framing, cancel)) break;
                    int length = BinaryPrimitives.ReadInt32LittleEndian(framing);
                    if (length is <= 0 or > 64 * 1024 * 1024) break;
                    byte[] payload = ArrayPool<byte>.Shared.Rent(length);
                    try
                    {
                        if (!await ReadExactlyAsync(stream, payload.AsMemory(0, length), cancel)) break;
                        string request = Encoding.UTF8.GetString(payload, 0, length);
                        string? response;
                        try { response = _request(request); }
                        catch (Exception ex)
                        {
                            response = JsonSerializer.Serialize(new
                            {
                                type = "error",
                                message = ex.Message
                            }, _json);
                        }
                        if (response == null) continue;
                        byte[] bytes = Encoding.UTF8.GetBytes(response);
                        BinaryPrimitives.WriteInt32LittleEndian(framing, bytes.Length);
                        await stream.WriteAsync(framing, cancel);
                        await stream.WriteAsync(bytes, cancel);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(payload);
                    }
                }
            }
            catch (IOException) { }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                lock (_sync) _clients.Remove(client);
                client.Dispose();
            }
        }

        private static async Task<bool> ReadExactlyAsync(Stream stream, Memory<byte> buffer, CancellationToken cancel)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer[offset..], cancel);
                if (read == 0) return false;
                offset += read;
            }
            return true;
        }

        public void Dispose()
        {
            _dispose.Cancel();
            _listener.Stop();
            lock (_sync)
            {
                foreach (TcpClient client in _clients) client.Dispose();
                _clients.Clear();
            }
        }
    }

    private string? HandleBlenderLiveLinkRequest(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        string type = root.TryGetProperty("type", out JsonElement typeElement)
            ? typeElement.GetString() ?? ""
            : "";

        return type switch
        {
            "handshake" => JsonSerializer.Serialize(new
            {
                type = "handshake",
                name = "Tool Hazard",
                protocol = 1,
                connected = true,
                live = _blenderLiveLink != null,
                model = Path.GetFileName(_path ?? "")
            }),
            "get_session" => CreateBlenderLiveLinkSession(),
            "sync_obj" => SyncBlenderLiveLinkObj(root),
            "status" => JsonSerializer.Serialize(new
            {
                type = "status",
                live = _blenderLiveLink != null,
                model = Path.GetFileName(_path ?? ""),
                paused = _blenderLiveLinkPaused,
                message = ""
            }),
            "pause" => SetBlenderLiveLinkPaused(root),
            "resume" => SetBlenderLiveLinkPaused(root, false),
            _ => JsonSerializer.Serialize(new { type = "error", message = $"Unknown request type: {type}" })
        };
    }

    private bool _blenderLiveLinkPaused;

    private string CreateBlenderLiveLinkSession()
    {
        if (!IsHumanoidTPoseModel())
            return JsonSerializer.Serialize(new { type = "error", message = "No supported humanoid T-pose model is loaded." });

        try
        {
            ApplyHumanoidTPoseTransforms();
            string tempDir = Path.Combine(Path.GetTempPath(), "ToolHazard", "BlenderLiveLink");
            Directory.CreateDirectory(tempDir);
            string objPath = Path.Combine(tempDir, "live_tpose.obj");
            ExportTPoseObjAndMtl(objPath);

            var visible = _renderParts.Where(part => part.Visible).ToArray();
            var objects = visible.Select((part, index) => new
            {
                name = $"part_{index:D2}",
                vertex_count = part.Vertices.Length,
                face_count = part.Faces.Count,
                transform = MatrixValues(part.Transform)
            }).ToArray();

            return JsonSerializer.Serialize(new
            {
                type = "session",
                protocol = 1,
                obj = objPath,
                mtl = Path.ChangeExtension(objPath, ".mtl"),
                texture = Path.ChangeExtension(objPath, ".png"),
                model = Path.GetFileName(_path ?? ""),
                obj_count = objects.Length,
                objects
            });
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { type = "error", message = ex.Message });
        }
    }

    private string SyncBlenderLiveLinkObj(JsonElement root)
    {
        if (_blenderLiveLinkPaused)
            return JsonSerializer.Serialize(new { type = "paused", message = "Blender live sync is paused." });
        if (!root.TryGetProperty("obj", out JsonElement objElement) || objElement.ValueKind != JsonValueKind.String)
            return JsonSerializer.Serialize(new { type = "error", message = "sync_obj requires an obj path." });

        string objPath = objElement.GetString() ?? "";
        if (string.IsNullOrWhiteSpace(objPath))
            return JsonSerializer.Serialize(new { type = "error", message = "OBJ path is empty." });
        try
        {
            ImportTPoseObjAndRestore(objPath);
            BeginInvoke(new Action(() =>
            {
                LoadSelectedMesh();
                ApplyCurrentPose();
                _viewport.Invalidate();
            }));
            return JsonSerializer.Serialize(new
            {
                type = "synced",
                model = Path.GetFileName(_path ?? ""),
                vertices = _renderParts.Sum(part => part.Vertices.Length)
            });
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { type = "error", message = ex.Message });
        }
    }

    private string SetBlenderLiveLinkPaused(JsonElement root, bool? requested = null)
    {
        bool paused = requested ?? (root.TryGetProperty("paused", out JsonElement pausedElement)
            && pausedElement.ValueKind == JsonValueKind.True);
        _blenderLiveLinkPaused = paused;
        return JsonSerializer.Serialize(new
        {
            type = "status",
            live = _blenderLiveLink != null,
            paused,
            model = Path.GetFileName(_path ?? ""),
            message = paused ? "Live sync paused." : "Live sync resumed."
        });
    }

    private void ToggleBlenderLiveLink()
    {
        if (_blenderLiveLink != null)
        {
            _blenderLiveLink.Dispose();
            _blenderLiveLink = null;
            _blenderLiveLinkPaused = false;
            Text = "Tool Hazard Model Viewer - RE1 / RE2 / RE3 / Survivor PC / RE4 / White Day";
            MessageBox.Show(this, "Blender live link stopped.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (!IsHumanoidTPoseModel())
        {
            MessageBox.Show(this, "Load a humanoid classic RE or Survivor NAB model before starting the Blender live link.",
                Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        const int port = 47821;
        var server = new BlenderLiveLinkServer(port, HandleBlenderLiveLinkRequest);
        if (!server.Start())
        {
            server.Dispose();
            MessageBox.Show(this, $"Could not start the Blender live-link server on 127.0.0.1:{port}.",
                Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        _blenderLiveLink = server;
        _blenderLiveLinkPaused = false;
        Text = "Tool Hazard Model Viewer - Live link to Blender: 127.0.0.1:47821";
        MessageBox.Show(this,
            "Blender live-link server started at 127.0.0.1:47821.\n\nInstall the Tool Hazard Blender add-on, connect, and choose Get T-pose Session.",
            Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _blenderLiveLink?.Dispose();
        _blenderLiveLink = null;
        base.OnFormClosed(e);
    }
}
