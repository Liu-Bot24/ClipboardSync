using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;
using ClipboardSync.Core;

namespace ClipboardSync.Platform;

internal sealed class DeviceBinding
{
    public static DeviceBinding? Active { get; private set; }
    public static string DirectoryPath { get; private set; } = "";
    public static string ProfilePath => Path.Combine(DirectoryPath, "pairing.json");
    public string Origin { get; }
    public string Pin { get; }
    public string DeviceId { get; }
    public string DeviceName { get; }
    private readonly string _keyName;
    private static readonly UTF8Encoding Utf8 = new(false);

    private DeviceBinding(JsonObject binding, string id, string name, bool create)
    {
        var uri = new Uri(binding.GetStringOrNull("url") ?? "", UriKind.Absolute);
        Pin = binding.GetStringOrNull("pin") ?? "";
        if (uri.Scheme != "https" || uri.UserInfo.Length != 0 || uri.PathAndQuery != "/" ||
            uri.Fragment.Length != 0 || !System.Text.RegularExpressions.Regex.IsMatch(Pin, "^[0-9a-f]{64}$"))
            throw new InvalidDataException("Invalid pairing profile");
        Origin = uri.GetLeftPart(UriPartial.Authority);
        DeviceId = id;
        DeviceName = name;
        _keyName = "ClipboardSync.Device." + Hash(Utf8.GetBytes(id));
        if (!CngKey.Exists(_keyName))
        {
            if (!create) throw new InvalidOperationException("Device identity unavailable");
            using var created = CngKey.Create(CngAlgorithm.ECDsaP256, _keyName, new CngKeyCreationParameters
            {
                ExportPolicy = CngExportPolicies.None, KeyUsage = CngKeyUsages.Signing
            });
        }
    }

    public static DeviceBinding FromFile(string path, ClientSettings settings, bool create)
    {
        if (new FileInfo(path).Length > 4096) throw new InvalidDataException();
        return new DeviceBinding(JsonLite.ParseObject(File.ReadAllText(path)), settings.DeviceId, settings.DeviceName, create);
    }

    public static void Load(string directory, ClientSettings settings)
    {
        DirectoryPath = directory;
        if (File.Exists(ProfilePath)) Activate(FromFile(ProfilePath, settings, false));
    }

    public static void Activate(DeviceBinding binding)
    {
        Active = binding;
        // Framework 4.8 ClientWebSocket uses ServicePointManager for TLS. This
        // process connects only to the bound origin. Never install a system CA.
        ServicePointManager.ServerCertificateValidationCallback = binding.Trusted;
    }

    public void Save(string path)
    {
        var data = new JsonObject();
        data.Set("url", JsonValue.FromString(Origin));
        data.Set("pin", JsonValue.FromString(Pin));
        File.WriteAllBytes(path, JsonLite.SerializeToUtf8Bytes(JsonValue.FromObject(data)));
    }

    private static string Hash(byte[] data)
    {
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
    }

    public bool Trusted(object sender, X509Certificate? cert, X509Chain? chain, SslPolicyErrors errors)
    {
        if (cert == null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0 ||
            Hash(cert.GetRawCertData()) != Pin) return false;
        using var leaf = new X509Certificate2(cert);
        return DateTime.UtcNow >= leaf.NotBefore.ToUniversalTime() && DateTime.UtcNow <= leaf.NotAfter.ToUniversalTime();
    }

    public JsonObject Identity()
    {
        using var key = CngKey.Open(_keyName);
        byte[] blob = key.Export(CngKeyBlobFormat.EccPublicBlob);
        if (blob.Length != 72) throw new CryptographicException();
        byte[] point = new byte[65];
        point[0] = 4;
        Buffer.BlockCopy(blob, 8, point, 1, 64);
        var result = new JsonObject();
        result.Set("deviceId", JsonValue.FromString(DeviceId));
        result.Set("deviceName", JsonValue.FromString(DeviceName));
        result.Set("publicKey", JsonValue.FromString(Convert.ToBase64String(point)));
        result.Set("pin", JsonValue.FromString(Pin));
        return result;
    }

    public string Sign(Uri uri, string method, byte[]? body = null)
    {
        if ((uri.Scheme != "https" && uri.Scheme != "wss") ||
            !uri.Authority.Equals(new Uri(Origin).Authority, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Hub binding mismatch");
        string nonce = Guid.NewGuid().ToString("N");
        string time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        string data = string.Join("\n", "ClipboardSync/1", Pin, DeviceId, time, nonce, method, uri.PathAndQuery, Hash(body ?? Array.Empty<byte>()));
        using var key = CngKey.Open(_keyName);
        using var ecdsa = new ECDsaCng(key) { HashAlgorithm = CngAlgorithm.Sha256 };
        string proof = Convert.ToBase64String(ecdsa.SignData(Utf8.GetBytes(data)));
        return "Device " + DeviceId + ":" + time + ":" + nonce + ":raw:" + proof;
    }

    public async Task<JsonObject> Call(string path, JsonObject? body = null)
    {
        var uri = new Uri(Origin + path);
        var data = body == null ? null : JsonLite.SerializeToUtf8Bytes(JsonValue.FromObject(body));
        using var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
        handler.ServerCertificateCustomValidationCallback = (request, cert, chain, errors) => Trusted(request, cert, chain, errors);
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 1024 * 1024 };
        using var request = new HttpRequestMessage(data == null ? HttpMethod.Get : HttpMethod.Post, uri);
        if (data != null)
        {
            request.Content = new ByteArrayContent(data);
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        }
        request.Headers.Add("Authorization", Sign(uri, request.Method.Method, data));
        using var response = await client.SendAsync(request).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return JsonLite.ParseObject(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
    }

    public static async Task Command(string[] args)
    {
        var config = JsonLite.ParseObject(File.ReadAllText(ConfigStore.DefaultNativeConfigPath()));
        var settings = new ClientSettings { DeviceId = config.GetStringOrNull("deviceId") ?? throw new InvalidDataException(),
            DeviceName = config.GetStringOrNull("deviceName") ?? Environment.MachineName };
        var binding = FromFile(args[1], settings, args[0] == "--pair-export");
        var result = binding.Identity();
        if (args[0] != "--pair-export")
        {
            Activate(binding);
            result = await binding.Call("/health").ConfigureAwait(false);
            var roster = await binding.Call("/v1/devices").ConfigureAwait(false);
            result.Set("devices", JsonValue.FromArray(new System.Collections.Generic.List<JsonValue>(roster.GetArrayOrNull("devices") ?? Array.Empty<JsonValue>())));
            if (args[0] == "--pair-probe")
            {
                using var rest = new HttpHubRestClient();
                var client = new HubClient(() => settings with { HubUrl = binding.Origin }, new HubClientOptions
                { TransportFactory = new ClientWebSocketTransportFactory(), RestClient = rest });
                var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                client.OnStatus += status => { if (status.State == "connected") ready.TrySetResult(true); };
                client.Start();
                try
                {
                    if (await Task.WhenAny(ready.Task, Task.Delay(12000)) != ready.Task) throw new TimeoutException();
                    await client.RefreshConfigAsync();
                    result.Set("policyReady", JsonValue.FromBool(client.ReceiverPolicyReady));
                }
                finally { client.Stop(); }
            }
        }
        using var output = new FileStream(args[2], FileMode.CreateNew, FileAccess.Write);
        byte[] content = JsonLite.SerializeToUtf8Bytes(JsonValue.FromObject(result));
        output.Write(content, 0, content.Length);
    }
}
