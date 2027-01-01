using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Text;
using Rokat.Contracts.Media.Network;
using Rokat.Sfu.Rooms;

namespace Rokat.Sfu.Transport;

/// <summary>Owns the versioned Pion C ABI calls and native packet-buffer lifetimes.</summary>
internal sealed unsafe partial class PionNativeClient
{
    private const string LibraryName = "rokat_pion";
    private const int ExpectedAbiVersion = 10;
    // sfu_read_packet_v2 returns -3 for metadata-only RTCP; other negative results indicate native errors.
    private const int MetadataPacketResult = -3;
    private const int NativeAnswerBufferSize = 256 * 1024;
    private readonly Lock _lifecycleLock = new();
    private readonly ConcurrentDictionary<long, PionPacketHandler> _packetHandlers = new();
    private bool _started;
    private bool _stopped;
    private CancellationTokenSource? _packetShutdown;
    private Task? _packetReader;

    public bool IsRunning
    {
        get
        {
            lock (_lifecycleLock)
                return _started && !_stopped && _packetReader is { IsCompleted: false };
        }
    }

    public Exception? ReaderFailure
    {
        get
        {
            lock (_lifecycleLock)
                return _packetReader?.Exception?.GetBaseException();
        }
    }

    public void Start(int udpPort)
    {
        lock (_lifecycleLock)
        {
            if (_stopped) throw new InvalidOperationException("The Pion bridge has already stopped.");
            if (_started) return;

            int abiVersion;
            try
            {
                abiVersion = GetAbiVersionNative();
            }
            catch (EntryPointNotFoundException exception)
            {
                throw new InvalidOperationException(
                    "The Pion bridge does not expose sfu_abi_version; rebuild both the native bridge and SFU.",
                    exception);
            }
            if (abiVersion != ExpectedAbiVersion)
                throw new InvalidOperationException(
                    $"The Pion bridge ABI is version {abiVersion}; rebuild both the native bridge and SFU (expected {ExpectedAbiVersion}).");

            var packetShutdown = new CancellationTokenSource();
            try
            {
                CheckResult(StartNative(udpPort), "start Pion");
                var reader = Task.Factory.StartNew(() => ReadPackets(packetShutdown.Token),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                _packetShutdown = packetShutdown;
                _packetReader = reader;
                _started = true;
            }
            catch (Exception startupFailure)
            {
                try
                {
                    CheckResult(StopNative(), "clean up failed Pion startup");
                }
                catch (Exception cleanupFailure)
                {
                    startupFailure.Data["PionStartupCleanupFailure"] = cleanupFailure;
                }

                packetShutdown.Dispose();
                _stopped = true;
                throw;
            }
        }
    }

    public long CreateRoom()
    {
        EnsureStarted();
        var handle = CreateRoomNative();
        return handle > 0 ? handle : throw new InvalidOperationException("Pion could not create the room.");
    }

    public long CreatePeer(long roomHandle, int slot, int roomSize, int sourceCount)
    {
        EnsureStarted();
        var handle = roomHandle == 0
            ? CreatePeerNative(slot, roomSize, sourceCount)
            : CreatePeerInRoomNative(roomHandle, slot, roomSize, sourceCount);
        return handle > 0 ? handle : throw new InvalidOperationException("Pion could not create the peer.");
    }

    public static void CloseRoom(long roomHandle)
    {
        if (roomHandle <= 0) return;
        CheckResult(CloseRoomNative(roomHandle), "close Pion room");
    }

    public void RegisterPacketHandler(long handle, PionPacketHandler handler)
    {
        if (handle <= 0 || !_packetHandlers.TryAdd(handle, handler))
            throw new InvalidOperationException("The Pion peer packet route is already registered.");
    }

    public void UnregisterPacketHandler(long handle) => _packetHandlers.TryRemove(handle, out _);

    public static string AnswerOffer(long handle, string offer, bool trickle = false)
    {
        var offerBytes = Encoding.UTF8.GetBytes(offer + '\0');
        fixed (byte* offerPointer = offerBytes)
        {
            var answerBuffer = (byte*)NativeMemory.Alloc(NativeAnswerBufferSize);
            if (answerBuffer is null) throw new OutOfMemoryException();

            try
            {
                var length = trickle
                    ? PeerTrickleAnswerNative(handle, (sbyte*)offerPointer, (sbyte*)answerBuffer, NativeAnswerBufferSize)
                    : PeerAnswerNative(handle, (sbyte*)offerPointer, (sbyte*)answerBuffer, NativeAnswerBufferSize);
                return length <= 0
                    ? throw new InvalidOperationException($"Pion could not answer the offer ({length}).")
                    : Encoding.UTF8.GetString(new ReadOnlySpan<byte>(answerBuffer, length));
            }
            finally
            {
                NativeMemory.Free(answerBuffer);
            }
        }
    }

    public static int TakeIceCandidate(long handle, Span<byte> target)
    {
        fixed (byte* bytes = target)
        {
            var result = TakeIceCandidateNative(handle, bytes, target.Length);
            CheckResult(result, "read ICE candidate");
            return result;
        }
    }

    public static int RenewTurn(long handle, Guid accountId, string relay)
    {
        var account = Encoding.UTF8.GetBytes(accountId.ToString("N") + '\0');
        var address = Encoding.UTF8.GetBytes(relay + '\0');
        fixed (byte* accountPointer = account)
        fixed (byte* addressPointer = address)
        {
            try
            {
                return RenewTurnNative(handle, (sbyte*)accountPointer, (sbyte*)addressPointer);
            }
            catch (EntryPointNotFoundException)
            {
                return -1;
            }
        }
    }

    public static void AddIceCandidate(long handle, ReadOnlySpan<byte> candidate)
    {
        fixed (byte* bytes = candidate)
            CheckResult(AddIceCandidateNative(handle, bytes, candidate.Length), "apply ICE candidate");
    }

    private static int ReadPacketCore(byte[] buffer, int timeoutMs, out long peer, out int kind,
        out int sourceSlot, out int sourceKind)
    {
        long nativePeer = 0;
        var nativeKind = 0;
        var nativeSourceSlot = -1;
        var nativeSourceKind = -1;
        int result;
        fixed (byte* packetPointer = buffer)
        {
            result = ReadPacketNative(&nativePeer, &nativeKind, &nativeSourceSlot, &nativeSourceKind, packetPointer,
                buffer.Length, timeoutMs);
        }

        peer = nativePeer;
        kind = nativeKind;
        sourceSlot = nativeSourceSlot;
        sourceKind = nativeSourceKind;
        return result;
    }

    public static void WriteRtp(long subscriber, int sourceSlot, int sourceKind, ScreenVideoCodec screenCodec,
        ReadOnlySpan<byte> packet, ushort? sequence, bool? marker, int frameMarkFirst, int frameMarkSecond)
    {
        fixed (byte* packetPointer = packet)
        {
            CheckResult(WriteRtpNative(subscriber, sourceSlot, sourceKind, (int)screenCodec,
                (int?)sequence ?? -1, marker is { } value ? value ? 1 : 0 : -1, frameMarkFirst, frameMarkSecond,
                packetPointer, packet.Length), "write RTP");
        }
    }

    public static int ReadNetworkFeedback(long handle, int epoch, Span<TransportFeedbackSample> samples)
    {
        // The final 16 bytes are the send/receive timestamps for one matched acknowledged packet.
        const int recordSize = 76;
        Span<byte> buffer = stackalloc byte[64 * recordSize];
        fixed (byte* data = buffer)
        {
            var count = ReadNetworkFeedbackNative(handle, epoch, data, buffer.Length);
            if (count < 0 || count > samples.Length || count > 64) return -1;
            for (var i = 0; i < count; i++)
            {
                var row = buffer.Slice(i * recordSize, recordSize);
                samples[i] = new TransportFeedbackSample(ReadLong(row), ReadLong(row[8..]), ReadLong(row[16..]), ReadLong(row[24..]),
                    ReadInt(row[32..]), ReadInt(row[36..]), ReadInt(row[40..]), ReadInt(row[44..]),
                    ReadInt(row[48..]), ReadInt(row[52..]), ReadInt(row[56..]), ReadLong(row[60..]),
                    ReadLong(row[68..]));
            }
            return count;
        }
        static long ReadLong(ReadOnlySpan<byte> row) => BinaryPrimitives.ReadInt64LittleEndian(row);
        static int ReadInt(ReadOnlySpan<byte> row) => BinaryPrimitives.ReadInt32LittleEndian(row);
    }

    public static bool ConfigureNetwork(long handle, int epoch, ScreenNetworkDecision decision) =>
        ConfigureNetworkNative(handle, epoch, decision.CapacityKbps * 1000, decision.ProbeKbps * 1000, decision.ProbeId) == 1;

    [LibraryImport(LibraryName, EntryPoint = "sfu_read_network_feedback")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int ReadNetworkFeedbackNative(long handle, int epoch, byte* buffer, int length);

    [LibraryImport(LibraryName, EntryPoint = "sfu_configure_network")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int ConfigureNetworkNative(long handle, int epoch, int capacity, int extra, int probeId);

    public static int RequestVideoKeyframe(long handle, int sourceKind, ScreenVideoCodec screenCodec) =>
        RequestVideoKeyframeNative(handle, sourceKind, (int)screenCodec);

    public static bool TrySendScreenTargetBitrate(long handle, int bitrateKbps, ScreenVideoCodec screenCodec) =>
        SendScreenTargetBitrateNative(handle, (int)screenCodec, bitrateKbps) == 1;

    public static bool SetScreenCodec(long handle, ScreenVideoCodec screenCodec) =>
        SetScreenCodecNative(handle, (int)screenCodec) == 0;

    public static int GetPeerState(long handle) => GetPeerStateNative(handle);

    public static void ClosePeer(long handle)
    {
        if (handle <= 0) return;
        CheckResult(ClosePeerNative(handle), "close peer");
    }

    public static int ActivePeers => GetActivePeersNative();
    public static long IngressDrops => GetIngressDropsNative();

    public void Stop()
    {
        Task? reader;
        CancellationTokenSource? shutdown;
        lock (_lifecycleLock)
        {
            if (_stopped) return;
            reader = _packetReader;
            shutdown = _packetShutdown;
            shutdown?.Cancel();
        }

        try
        {
            // The host supervises reader faults. Still wait for the reader before stopping native Pion.
            reader?.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
            lock (_lifecycleLock)
            {
                if (_started) CheckResult(StopNative(), "stop Pion");
            }
        }
        finally
        {
            lock (_lifecycleLock)
            {
                _stopped = true;
                _started = false;
                _packetHandlers.Clear();
                _packetReader = null;
                _packetShutdown = null;
                shutdown?.Dispose();
            }
        }
    }

    private void ReadPackets(CancellationToken cancellationToken)
    {
        var buffer = new byte[1500];
        while (!cancellationToken.IsCancellationRequested)
        {
            var length = ReadPacketCore(buffer, 100, out var peer, out var kind, out var sourceSlot,
                out var sourceKind);
            var metadataPacket = length == MetadataPacketResult;
            switch (length)
            {
                case < 0 when !metadataPacket:
                    {
                        if (cancellationToken.IsCancellationRequested) return;
                        throw new InvalidOperationException($"The Pion packet reader failed ({length}).");
                    }
                case 0:
                    {
                        continue;
                    }
            }
            if (!_packetHandlers.TryGetValue(peer, out var handler)) continue;

            try
            {
                handler(peer, kind, sourceSlot, sourceKind,
                    metadataPacket ? ReadOnlySpan<byte>.Empty : buffer.AsSpan(0, length));
            }
            catch (InvalidOperationException) { }
            catch (ArgumentOutOfRangeException) { }
        }
    }

    private void EnsureStarted()
    {
        lock (_lifecycleLock)
        {
            if (!_started || _stopped) throw new InvalidOperationException("The Pion bridge is not running.");
        }
    }

    private static void CheckResult(int result, string operation)
    {
        if (result < 0) throw new InvalidOperationException($"Could not {operation} ({result}).");
    }

    [LibraryImport(LibraryName, EntryPoint = "sfu_start")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int StartNative(int udpPort);

    [LibraryImport(LibraryName, EntryPoint = "sfu_abi_version")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int GetAbiVersionNative();

    [LibraryImport(LibraryName, EntryPoint = "sfu_peer_create_v2")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial long CreatePeerNative(int slot, int roomSize, int sourceCount);

    [LibraryImport(LibraryName, EntryPoint = "sfu_room_create")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial long CreateRoomNative();

    [LibraryImport(LibraryName, EntryPoint = "sfu_room_close")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int CloseRoomNative(long roomHandle);

    [LibraryImport(LibraryName, EntryPoint = "sfu_peer_create_in_room")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial long CreatePeerInRoomNative(long roomHandle, int slot, int roomSize, int sourceCount);

    [LibraryImport(LibraryName, EntryPoint = "sfu_peer_answer")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int PeerAnswerNative(long peer, sbyte* offer, sbyte* answer, int capacity);

    [LibraryImport(LibraryName, EntryPoint = "sfu_peer_answer_trickle")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int PeerTrickleAnswerNative(long peer, sbyte* offer, sbyte* answer, int capacity);

    [LibraryImport(LibraryName, EntryPoint = "sfu_renew_turn")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int RenewTurnNative(long peer, sbyte* account, sbyte* relay);

    [LibraryImport(LibraryName, EntryPoint = "sfu_take_ice_candidate")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int TakeIceCandidateNative(long peer, byte* buffer, int capacity);

    [LibraryImport(LibraryName, EntryPoint = "sfu_add_ice_candidate")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int AddIceCandidateNative(long peer, byte* buffer, int length);

    [LibraryImport(LibraryName, EntryPoint = "sfu_read_packet_v2")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int ReadPacketNative(long* peer, int* kind, int* sourceSlot, int* sourceKind,
        byte* buffer, int capacity, int timeoutMs);

    [LibraryImport(LibraryName, EntryPoint = "sfu_write_rtp_v4")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int WriteRtpNative(long subscriber, int sourceSlot, int sourceKind, int screenCodec,
        int sequence, int marker, int frameMarkFirst, int frameMarkSecond, byte* buffer, int length);

    [LibraryImport(LibraryName, EntryPoint = "sfu_request_video_keyframe")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int RequestVideoKeyframeNative(long handle, int sourceKind, int screenCodec);

    [LibraryImport(LibraryName, EntryPoint = "sfu_set_screen_target_bitrate")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int SendScreenTargetBitrateNative(long handle, int screenCodec, int bitrateKbps);

    [LibraryImport(LibraryName, EntryPoint = "sfu_set_screen_codec")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int SetScreenCodecNative(long handle, int screenCodec);

    [LibraryImport(LibraryName, EntryPoint = "sfu_peer_state")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int GetPeerStateNative(long peer);

    [LibraryImport(LibraryName, EntryPoint = "sfu_peer_close")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int ClosePeerNative(long peer);

    [LibraryImport(LibraryName, EntryPoint = "sfu_stop")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int StopNative();

    [LibraryImport(LibraryName, EntryPoint = "sfu_ingress_drops")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial long GetIngressDropsNative();

    [LibraryImport(LibraryName, EntryPoint = "sfu_active_peers")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int GetActivePeersNative();
}

internal delegate void PionPacketHandler(long peer, int kind, int sourceSlot, int sourceKind,
    ReadOnlySpan<byte> packet);
