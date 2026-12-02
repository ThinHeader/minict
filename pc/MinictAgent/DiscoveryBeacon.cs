using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace MinictAgent;

/// <summary>周期性 UDP 广播，让手机端零配置发现本机。</summary>
internal sealed class DiscoveryBeacon : IDisposable
{
    public const int DiscoveryPort = 47820;

    private readonly int _tcpPort;
    private readonly UdpClient _udp;
    private readonly List<IPAddress> _broadcastTargets = new();
    private System.Threading.Timer? _timer;
    private int _sourceW;
    private int _sourceH;

    public string DeviceId { get; }
    public string LocalAddress { get; private set; } = "0.0.0.0";

    public Func<bool>? AllowControlProvider { get; set; }

    public DiscoveryBeacon(int tcpPort)
    {
        _tcpPort = tcpPort;
        _udp = new UdpClient { EnableBroadcast = true };
        try
        {
            _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        }
        catch { }
        DeviceId = BuildDeviceId();
        RefreshNetwork();
    }

    public void SetSourceSize(int w, int h)
    {
        _sourceW = w;
        _sourceH = h;
    }

    public void Start()
    {
        if (_timer is not null) return;
        _timer = new System.Threading.Timer(_ => SendOnce(), null, 0, 1500);
    }

    private static string BuildDeviceId()
    {
        string seed = Environment.MachineName;
        try
        {
            var mac = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                            n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .Select(n => n.GetPhysicalAddress().ToString())
                .FirstOrDefault(m => !string.IsNullOrEmpty(m));
            if (!string.IsNullOrEmpty(mac))
                seed += "|" + mac;
        }
        catch { }

        var hash = SHA1.HashData(Encoding.UTF8.GetBytes(seed));
        return Convert.ToHexString(hash)[..12].ToLowerInvariant();
    }

    public void RefreshNetwork()
    {
        _broadcastTargets.Clear();
        _broadcastTargets.Add(IPAddress.Broadcast);

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (ua.IPv4Mask is null) continue;

                    var addr = ua.Address.GetAddressBytes();
                    var mask = ua.IPv4Mask.GetAddressBytes();
                    var bc = new byte[4];
                    for (int i = 0; i < 4; i++)
                        bc[i] = (byte)(addr[i] | (mask[i] ^ 0xFF));

                    var broadcast = new IPAddress(bc);
                    if (!_broadcastTargets.Contains(broadcast))
                        _broadcastTargets.Add(broadcast);

                    // 记录第一个非回环地址，供手机端在广播被拦截时手动输入
                    if (LocalAddress == "0.0.0.0" && bc[0] != 127)
                        LocalAddress = ua.Address.ToString();
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[discovery] refresh failed: " + ex.Message);
        }

        if (LocalAddress == "0.0.0.0")
            LocalAddress = "127.0.0.1";
    }

    private void SendOnce()
    {
        try
        {
            var payloadObj = new
            {
                m = "MINICT",
                id = DeviceId,
                name = Environment.MachineName,
                host = LocalAddress,
                port = _tcpPort,
                w = _sourceW,
                h = _sourceH,
                allow = AllowControlProvider?.Invoke() == false ? 0 : 1
            };

            byte[] data = Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(payloadObj));
            var endpoint = new IPEndPoint(IPAddress.Broadcast, DiscoveryPort);

            foreach (var target in _broadcastTargets)
            {
                endpoint.Address = target;
                try { _udp.Send(data, data.Length, endpoint); }
                catch { }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("[discovery] send failed: " + ex.Message);
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
        try { _udp.Dispose(); } catch { }
    }
}
