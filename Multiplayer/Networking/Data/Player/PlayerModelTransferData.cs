using Multiplayer.Networking.Packets.Common.PlayerModel;
using Multiplayer.Networking.TransportLayers;
using System;
using System.IO;


namespace Multiplayer.Networking.Data.Player;

internal enum Status
{
    Error,
    Success,
    WaitingForBuffer,
}

internal class PlayerModelTransferData : IDisposable
{
    public const int CHUNK_SIZE = 16 * 1024; // 16 KB
    public const int PACKET_HEADER = 4 + 2 + 4 + 64 + 4; // PacketType (4 bytes) + ChunkIndex (2 bytes) + SHA256 hash length (4 bytes) + SHA256 hash (64 bytes) + Chunk[] length (4 bytes)

    internal string CharacterId { get; private set; }
    internal string SHA256Hash { get; private set; }

    internal ITransportPeer Peer { get; private set; }
    internal bool IsComplete => _currentChunkIndex >= TotalChunks;
    internal bool HasFailed { get; private set; }
    internal float Progress => (float)_currentChunkIndex / TotalChunks;
    internal string FilePath { get; private set; }
    internal int Length => _bundleSize;
    internal ushort TotalChunks { get; private set; }

    private bool _isSending = false;
    private int _bundleSize;
    private ushort _currentChunkIndex;
    private BinaryWriter _writer;
    private BinaryReader _reader;
    private Action<ITransportPeer, CommonModelChunkPacket> _Sender;

    internal PlayerModelTransferData(string filePath, string characterId, string sha256Hash, int bundleSize, ITransportPeer peer, bool sending, Action<ITransportPeer, CommonModelChunkPacket> SenderCallback = null)
    {
        FilePath = filePath;
        CharacterId = characterId;
        SHA256Hash = sha256Hash;
        _bundleSize = bundleSize;
        TotalChunks = (ushort)Math.Ceiling((double)_bundleSize / CHUNK_SIZE);

        Peer = peer;
        _isSending = sending;
        _Sender = SenderCallback;

        if (_isSending)
        {
            if (SenderCallback  == null)
            {
                throw new ArgumentNullException(nameof(SenderCallback), "Sender callback must be provided when sending a model transfer");
            }

            Stream fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            _reader = new BinaryReader(fileStream);
        }
        else
        {
            Stream fileStream = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
            fileStream.SetLength(_bundleSize);
            _writer = new BinaryWriter(fileStream);
        }
    }

    internal void WriteChunk(byte[] chunkData, ushort chunkIndex, ITransportPeer peer)
    {
        if (_isSending)
        {
            Multiplayer.LogWarning($"Attempted to write chunk for model transfer with SHA256 hash {SHA256Hash} while in sending mode");
            return;
        }

        if (Peer != peer)
        {
            Multiplayer.LogWarning($"Received chunk for model transfer with SHA256 hash {SHA256Hash} from unexpected peer");
            return;
        }

        if (chunkIndex != _currentChunkIndex)
        {
            Multiplayer.LogWarning($"Received chunk index {chunkIndex} does not match expected index {_currentChunkIndex} for characterId {CharacterId} and SHA256 hash {SHA256Hash}");
            return;
        }

        if (chunkIndex >= TotalChunks)
        {
            Multiplayer.LogWarning($"Received chunk index {chunkIndex} exceeds total chunks {TotalChunks} for characterId {CharacterId} and SHA256 hash {SHA256Hash}");
            HasFailed = true;
            return;
        }

        try
        {
            long offset = (long)chunkIndex * CHUNK_SIZE;
            _writer.BaseStream.Seek(offset, SeekOrigin.Begin);
            _writer.Write(chunkData);
            _currentChunkIndex++;
        }
        catch (Exception ex)
        {
            Multiplayer.LogWarning($"Failed to write chunk index {chunkIndex} for model transfer with SHA256 hash {SHA256Hash}: {ex}");
            HasFailed = true;
        }

        if (IsComplete)
        {
            _writer.Close();
            _writer.Dispose();
            _writer = null;
            Multiplayer.Log($"Successfully received model with characterId {CharacterId} and SHA256 hash {SHA256Hash} from peer {Peer.Id}");
        }
    }

    internal Status TrySendNextChunk()
    {
        if (!_isSending)
        {
            Multiplayer.LogWarning($"Attempted to read chunk for model transfer with SHA256 hash {SHA256Hash} while in receiving mode");
            return Status.Error;
        }

        if (_currentChunkIndex >= TotalChunks)
        {
            return Status.Error;
        }

        if (Peer == null)
        {
            Multiplayer.LogWarning($"Attempted to send chunk for model transfer with SHA256 hash {SHA256Hash} but peer is null");
            HasFailed = true;
            return Status.Error;
        }

        try
        {
            long offset = (long)_currentChunkIndex * CHUNK_SIZE;
            _reader.BaseStream.Seek(offset, SeekOrigin.Begin);
            int bytesToRead = (int)Math.Min(CHUNK_SIZE, _bundleSize - offset);

            int totalBytes = bytesToRead + PACKET_HEADER;
            if (!Peer.CanFit(totalBytes,NetworkChannel.FileTransfer))
                return Status.WaitingForBuffer;

            byte[] chunkData = _reader.ReadBytes(bytesToRead);

            //Multiplayer.LogDebug(() => $"Sending Chunk {_currentChunkIndex} of {TotalChunks}, offset: {offset}, bytesToRead: {bytesToRead}, SHA256: {SHA256Hash}");
            _Sender(Peer, new CommonModelChunkPacket
            {
                SHA256Hash = SHA256Hash,
                ChunkIndex = _currentChunkIndex,
                ChunkData = chunkData
            });

            _currentChunkIndex++;
            return Status.Success;
        }
        catch (Exception ex)
        {
            Multiplayer.LogWarning($"Failed to read chunk index {_currentChunkIndex} for model transfer with SHA256 hash {SHA256Hash}: {ex}");
            HasFailed = true;
        }

        return Status.Error;
    }

    public void CancelTransfer()
    {
        if (_isSending)
        {
            _reader?.Close();
            _reader?.Dispose();
            _reader = null;
        }
        else
        {
            _writer?.Close();
            _writer?.Dispose();
            _writer = null;
            TryDeleteFile();
        }
        HasFailed = true;
    }

    internal void TryDeleteFile()
    {
        if (_isSending || string.IsNullOrEmpty(FilePath))
            return;

        try
        {
            if (File.Exists(FilePath))
                File.Delete(FilePath);
        }
        catch (Exception ex)
        {
            Multiplayer.LogWarning($"Failed to delete transfer file '{FilePath}': {ex.Message}");
        }
    }

    public void Dispose()
    {
        _reader?.Close();
        _reader?.Dispose();
        _writer?.Close();
        _writer?.Dispose();
    }
}
