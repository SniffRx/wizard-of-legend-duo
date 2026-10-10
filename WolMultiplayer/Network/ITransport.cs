using System;

namespace WolMultiplayer.Network
{
    // How a message should be delivered. TCP ignores this (its stream is always
    // reliable+ordered); UDP maps it to a LiteNetLib DeliveryMethod + channel.
    public enum DeliveryMode
    {
        ReliableOrdered, // spawns/deaths/room+pvp events/config/input — must arrive, in order
        Unreliable       // pos/HP/enemy snapshots + ping — latest-wins, stale drops are fine
    }

    // The transport owns ONLY connection lifecycle + raw typed message send/receive,
    // multiplexed across up to MaxPlayers-1 remote peers on the host (4-player support).
    //
    // connId is a TRANSPORT-level connection handle, stable per connection, assigned by
    // the transport itself (incrementing int). The host maps connId -> player slot in
    // NetManager during the join handshake; clients have exactly one implicit connection.
    //
    // Callbacks are wired by NetManager before Start*, and are invoked on the
    // transport's own net thread(s).
    internal interface ITransport
    {
        // Host: any peer connected. Client: the connection is up.
        bool IsConnected { get; }

        Action<int>? OnPeerConnected { get; set; }            // arg: connId
        Action<int, bool>? OnPeerDisconnected { get; set; }   // args: connId, wasUnexpected
        Action? OnConnectFailed { get; set; }                 // client dial fail / host bind fail
        Action<int, MsgType, byte[]>? OnMessage { get; set; } // args: connId, type, payload

        void StartHost(int port, int maxRemotePeers);
        void StartClient(string host, int port);
        void Send(int connId, MsgType type, byte[] data, DeliveryMode delivery);
        void Broadcast(MsgType type, byte[] data, DeliveryMode delivery); // host: every peer; client: == Send
        void Disconnect(int connId); // host kicks one peer (version mismatch / lobby full)
        void Poll();   // UDP pumps events here; TCP is a no-op (blocking read threads)
        void Stop();
    }
}
