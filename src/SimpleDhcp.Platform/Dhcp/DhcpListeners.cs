using System.Net;
using System.Net.Sockets;

namespace SimpleDhcp.Platform;

internal delegate void DatagramHandler(ReadOnlySpan<byte> data);

/// <summary>
/// 와일드카드 수신 소켓(0.0.0.0:67)을 프로세스에 하나만 두고 들어온 인터페이스 번호로 나누어 준다.
/// 같은 와일드카드 주소를 소켓 여럿이 공유하면 유니캐스트는 그중 하나에만 가고, 브로드캐스트가 모두에게
/// 가는지도 OS가 보장하지 않는다. Linux는 SO_BINDTODEVICE로 나뉘므로 장치마다 하나씩이다.
/// </summary>
internal sealed class DhcpListeners
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(IPAddress Address, int Port, string? Device), Listener> _listeners = [];

    /// <summary>열려 있는 수신 소켓 수.</summary>
    public int Count
    {
        get { lock (_gate) return _listeners.Count; }
    }

    /// <summary>
    /// 인터페이스로 들어온 자료를 받는다. 다른 프로그램이 포트를 쓰는지는 처음 열 때(Linux는 장치마다) 검사하며,
    /// 쓰고 있으면 SocketException이다. 돌려준 것을 Dispose하면 받기를 그치고, 마지막이면 소켓을 닫는다.
    /// </summary>
    public Subscription Subscribe(IPAddress address, int port, string? device, int interfaceIndex, DatagramHandler handler)
    {
        lock (_gate)
        {
            var key = (address, port, device);
            if (!_listeners.TryGetValue(key, out var listener))
            {
                // 장치에 묶지 않으면 우리 소켓이 있을 때 독점 검사가 우리 것 때문에 실패한다.
                // 장치에 묶은 소켓끼리는 부딪치지 않으므로 장치마다 검사한다
                if (port != 0 && (device is not null || _listeners.Count == 0)) CheckFree(address, port, device);
                _listeners[key] = listener = new Listener(address, port, device);
            }
            var subscription = new Subscription(this, key, listener, interfaceIndex, handler);
            listener.Add(subscription);
            return subscription;
        }
    }

    // 수신 소켓은 주소 공유를 켜므로, 다른 DHCP 서버가 있는지는 공유 없이 열어 보아 확인한다
    private static void CheckFree(IPAddress address, int port, string? device)
    {
        using var probe = UdpSockets.Create(device);
        if (OperatingSystem.IsWindows()) probe.ExclusiveAddressUse = true;
        probe.Bind(new IPEndPoint(address, port));
    }

    private Task Unsubscribe(Subscription subscription)
    {
        lock (_gate)
        {
            if (!subscription.Listener.Remove(subscription)) return Task.CompletedTask;
            _listeners.Remove(subscription.Key);
            return subscription.Listener.Close();
        }
    }

    internal sealed class Subscription : IAsyncDisposable
    {
        private readonly DhcpListeners _owner;

        internal Subscription(DhcpListeners owner, (IPAddress, int, string?) key, Listener listener, int interfaceIndex, DatagramHandler handler)
        {
            _owner = owner;
            Key = key;
            Listener = listener;
            InterfaceIndex = interfaceIndex;
            Handler = handler;
        }

        internal (IPAddress, int, string?) Key { get; }
        internal Listener Listener { get; }
        internal int InterfaceIndex { get; }
        internal DatagramHandler Handler { get; }

        /// <summary>실제로 묶인 포트.</summary>
        public int Port => Listener.Port;

        /// <summary>받기를 시작한다. 그 전에 온 자료는 소켓에 남아 있다.</summary>
        public void Start() => Listener.Start();

        internal void BreakSocketForTest() => Listener.BreakSocketForTest();

        public async ValueTask DisposeAsync() => await _owner.Unsubscribe(this).ConfigureAwait(false);
    }

    internal sealed class Listener
    {
        private readonly IPAddress _address;
        private readonly string? _device;
        private readonly Lock _gate = new();
        private readonly CancellationTokenSource _closed = new();
        private Subscription[] _subscribers = [];
        private Socket _socket;
        private Task? _reader;

        public int Port { get; }

        public Listener(IPAddress address, int port, string? device)
        {
            _address = address;
            _device = device;
            _socket = DhcpSockets.Open(address, port, device);
            Port = ((IPEndPoint)_socket.LocalEndPoint!).Port;
        }

        public void Add(Subscription subscription)
        {
            lock (_gate) _subscribers = [.. _subscribers, subscription];
        }

        /// <summary>남은 구독이 없으면 true.</summary>
        public bool Remove(Subscription subscription)
        {
            lock (_gate)
            {
                if (!_subscribers.Contains(subscription)) return false;
                _subscribers = _subscribers.Where(s => s != subscription).ToArray();
                return _subscribers.Length == 0;
            }
        }

        public void Start()
        {
            lock (_gate)
                if (!_closed.IsCancellationRequested) _reader ??= Task.Run(ReadAsync);
        }

        public Task Close()
        {
            lock (_gate)
            {
                _closed.Cancel();
                _socket.Dispose();
                return _reader ?? Task.CompletedTask;
            }
        }

        public void BreakSocketForTest()
        {
            lock (_gate) _socket.Dispose();
        }

        private Task ReadAsync() => DhcpSockets.ReadAsync(
            () => { lock (_gate) return _socket; },
            Reopen,
            (data, interfaceIndex) =>
            {
                Subscription[] current;
                lock (_gate) current = _subscribers;
                foreach (var subscriber in current)
                    if (subscriber.InterfaceIndex == interfaceIndex) subscriber.Handler(data);
            },
            _closed.Token);

        private void Reopen(Socket? old)
        {
            lock (_gate)
            {
                if (_closed.IsCancellationRequested || _socket != old) return;
                _socket.Dispose();
                _socket = DhcpSockets.Open(_address, Port, _device);
            }
        }
    }
}
