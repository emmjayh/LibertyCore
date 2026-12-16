using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Google.Protobuf;
using LibertyCore.Shared.Ipc;
using LibertyCore.Shared.Packets;
using LibertyCore.Shared.Persistence;
using LibertyCore.Shared.Protocol;
using LibertyCore.Shared.World;
using LibertyCore.World.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LibertyCore.World.Networking;

/// <summary>
/// Multi-port TCP server hosting both Unified World/Tutorial endpoints (11100 / 11000) and Open-World / RTT endpoints (11103 / 11003).
/// </summary>
public sealed class WorldTcpServerEngine(
    ILogger<WorldTcpServerEngine> logger,
    IOptions<WorldOptions> options,
    WorldPacketRouter router,
    ICharacterRepository characterRepository,
    WorldCommandChannel worldCommandChannel,
    WorldSessionRegistry? sessionRegistry = null)
{
    private readonly WorldOptions _options = options.Value;
    private readonly ConcurrentDictionary<Guid, Task> _activeClients = new();

    public async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!IPAddress.TryParse(_options.BindAddress, out IPAddress? bindIp))
        {
            logger.LogError("Invalid World BindAddress '{BindAddress}'.", _options.BindAddress);
            return;
        }

        var portsToBind = new List<(int Port, bool Optional)>();
        if (_options.TutorialListenPort > 0)
        {
            portsToBind.Add((_options.TutorialListenPort, false));
        }

        if (_options.OpenWorldListenPort > 0 && _options.OpenWorldListenPort != _options.TutorialListenPort)
        {
            portsToBind.Add((_options.OpenWorldListenPort, false));
        }

        foreach (int directPort in _options.DirectClientPorts)
        {
            if (directPort > 0 && portsToBind.All(p => p.Port != directPort))
            {
                portsToBind.Add((directPort, true));
            }
        }

        var listeners = new List<(int Port, Socket Socket)>();
        foreach ((int port, bool optional) in portsToBind)
        {
            try
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                socket.Bind(new IPEndPoint(bindIp, port));
                socket.Listen();
                listeners.Add((port, socket));
                logger.LogInformation("LibertyCore.World TCP listener bound on {Address}:{Port}", bindIp, port);
            }
            catch (SocketException ex) when (optional || ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                logger.LogInformation(
                    "World skipped port {Address}:{Port} ({Message}; external proxy or World process already bound).",
                    bindIp,
                    port,
                    ex.Message);
            }
            catch (Exception ex)
            {
                foreach ((_, Socket open) in listeners)
                {
                    open.Dispose();
                }

                logger.LogError(ex, "Failed to bind World listener on {Address}:{Port}.", bindIp, port);
                return;
            }
        }

        if (listeners.Count == 0)
        {
            logger.LogWarning("No World TCP ports available to bind; waiting for cancellation.");
            try
            {
                await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }

            return;
        }

        using var cancelReg = stoppingToken.Register(() =>
        {
            foreach ((_, Socket open) in listeners)
            {
                try
                {
                    open.Close();
                }
                catch
                {
                    // Ignore close exceptions during shutdown.
                }
            }
        });

        try
        {
            IEnumerable<Task> acceptLoops = listeners.Select(item => AcceptLoopAsync(item.Port, item.Socket, stoppingToken));
            await Task.WhenAll(acceptLoops).ConfigureAwait(false);
        }
        finally
        {
            if (!_activeClients.IsEmpty)
            {
                await Task.WhenAll(_activeClients.Values).ConfigureAwait(false);
            }

            foreach ((_, Socket open) in listeners)
            {
                open.Dispose();
            }
        }
    }

    private async Task AcceptLoopAsync(int listenPort, Socket listener, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            Socket clientSocket;
            try
            {
                clientSocket = await listener.AcceptAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error accepting World TCP connection on port {Port}.", listenPort);
                continue;
            }

            clientSocket.NoDelay = true;
            var session = new WorldSessionState(Guid.NewGuid(), listenPort);
            Task clientTask = HandleClientAsync(session, clientSocket, stoppingToken);
            _activeClients[session.SessionId] = clientTask;
        }
    }

    private async Task HandleClientAsync(WorldSessionState session, Socket socket, CancellationToken hostStoppingToken)
    {
        using CancellationTokenSource clientCts = CancellationTokenSource.CreateLinkedTokenSource(hostStoppingToken);
        CancellationToken cancellationToken = clientCts.Token;

        worldCommandChannel.Writer.TryWrite(new ClientConnectedCommand(session.SessionId));
        logger.LogInformation(
            "World TCP client connected on port {Port}: {RemoteEndpoint} (Session={SessionId})",
            session.ListenPort,
            socket.RemoteEndPoint,
            session.SessionId);

        var outboundChannel = Channel.CreateUnbounded<RawPacketFrame>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        await using var stream = new NetworkStream(socket, ownsSocket: true);
        var reader = PipeReader.Create(stream, new StreamPipeReaderOptions(bufferSize: _options.ReadBufferSize));

        Task writerTask = SendOutboundFramesAsync(session, stream, outboundChannel.Reader, clientCts);
        Task keepAliveTask = FileTimePingLoopAsync(session, outboundChannel.Writer, cancellationToken);
        sessionRegistry?.Register(session, outboundChannel.Writer);

        try
        {
            await ReceiveFramesAsync(session, reader, outboundChannel.Writer, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected shutdown or disconnect.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unhandled exception on World session {SessionId}; closing connection.", session.SessionId);
        }
        finally
        {
            await clientCts.CancelAsync().ConfigureAwait(false);
            outboundChannel.Writer.TryComplete();
            await reader.CompleteAsync().ConfigureAwait(false);

            try
            {
                await Task.WhenAll(writerTask, keepAliveTask).ConfigureAwait(false);
            }
            catch
            {
                // Shutdown cancellation is expected.
            }

            if (session.KeyExchangeCompleted)
            {
                try
                {
                    await characterRepository
                        .UpdateCharacterPositionAsync(session.CharacterId, (int)session.ZoneId, session.X, session.Y, session.Z, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to persist final coordinates for CharacterId={CharacterId}.", session.CharacterId);
                }
            }

            sessionRegistry?.Unregister(session.SessionId);
            worldCommandChannel.Writer.TryWrite(new ClientDisconnectedCommand(session.SessionId));
            _activeClients.TryRemove(session.SessionId, out _);
            logger.LogInformation("World session {SessionId} (port {Port}) disconnected.", session.SessionId, session.ListenPort);
        }
    }

    private async Task ReceiveFramesAsync(
        WorldSessionState session,
        PipeReader reader,
        ChannelWriter<RawPacketFrame> outboundWriter,
        CancellationToken cancellationToken)
    {
        bool maskDetected = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            ReadResult result = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            ReadOnlySequence<byte> buffer = result.Buffer;

            if (!maskDetected &&
                GateFrameCodec.TryDetectFrameLengthXorMask(buffer, _options.MaxPacketPayloadBytes, out uint detectedMask))
            {
                session.FrameLengthXorMask = detectedMask;
                maskDetected = true;
                if (detectedMask != GateOpcodes.FrameLengthXorMask)
                {
                    logger.LogInformation(
                        "World session {SessionId} auto-detected client FrameLengthXorMask=0x{Mask:X8}.",
                        session.SessionId,
                        detectedMask);
                }
            }

            uint activeMask = session.FrameLengthXorMask;
            while (GateFrameCodec.TryReadFrame(
                       ref buffer,
                       _options.MaxPacketPayloadBytes,
                       activeMask,
                       out RawPacketFrame frame,
                       out string? error))
            {
                if (session.C2SDecrypt is not null)
                {
                    frame = DecryptClientFrame(session, frame);
                }

                bool keepAlive = await router
                    .HandleFrameAsync(session, frame, outboundWriter, cancellationToken)
                    .ConfigureAwait(false);
                if (!keepAlive)
                {
                    reader.AdvanceTo(buffer.Start);
                    return;
                }
            }

            if (!GateFrameCodec.TryReadFrame(ref buffer, _options.MaxPacketPayloadBytes, activeMask, out _, out string? frameError) &&
                frameError is not null)
            {
                logger.LogWarning("World framing error on session {SessionId}: {Error}", session.SessionId, frameError);
                reader.AdvanceTo(buffer.Start, buffer.End);
                return;
            }

            reader.AdvanceTo(buffer.Start, buffer.End);

            if (result.IsCompleted)
            {
                break;
            }
        }
    }

    private RawPacketFrame DecryptClientFrame(WorldSessionState session, RawPacketFrame frame)
    {
        Rc4State? cipher = session.C2SDecrypt;
        if (cipher is null || frame.Payload.IsEmpty || frame.Opcode == WorldOpcodes.ZoneEnterRequestC2S)
        {
            return frame;
        }

        if (System.Runtime.InteropServices.MemoryMarshal.TryGetArray(frame.Payload, out ArraySegment<byte> segment)
            && segment.Array is not null)
        {
            cipher.Process(segment.Array.AsSpan(segment.Offset, segment.Count));
            return new RawPacketFrame(frame.Opcode, segment.Array.AsMemory(segment.Offset, segment.Count));
        }

        byte[] copied = frame.Payload.ToArray();
        cipher.Process(copied);
        return new RawPacketFrame(frame.Opcode, copied);
    }

    private async Task SendOutboundFramesAsync(
        WorldSessionState session,
        NetworkStream stream,
        ChannelReader<RawPacketFrame> reader,
        CancellationTokenSource clientCts)
    {
        byte[]? sendBuffer = null;
        try
        {
            await foreach (RawPacketFrame frame in reader.ReadAllAsync(clientCts.Token).ConfigureAwait(false))
            {
                int totalLength = GateFrameCodec.HeaderSize + frame.Payload.Length;
                if (sendBuffer is null || sendBuffer.Length < totalLength)
                {
                    sendBuffer = new byte[Math.Max(totalLength, 4096)];
                }

                int written = GateFrameCodec.WriteFrame(sendBuffer.AsSpan(0, totalLength), frame.Opcode, frame.Payload.Span, session.FrameLengthXorMask);
                await stream.WriteAsync(sendBuffer.AsMemory(0, written), clientCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (clientCts.IsCancellationRequested)
        {
            // Expected on disconnect.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Error writing outbound World frame on session {SessionId}.", session.SessionId);
            await clientCts.CancelAsync().ConfigureAwait(false);
        }
    }

    private async Task FileTimePingLoopAsync(
        WorldSessionState session,
        ChannelWriter<RawPacketFrame> outboundWriter,
        CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!session.KeyExchangeCompleted)
                {
                    continue;
                }

                var ping = new ZoneServerFileTimePing
                {
                    FiletimeUtc = DateTime.UtcNow.ToFileTimeUtc()
                };
                outboundWriter.TryWrite(new RawPacketFrame(WorldOpcodes.ZoneFileTimePingS2C, ping.ToByteArray()));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Clean exit.
        }
    }
}
