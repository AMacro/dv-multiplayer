namespace Multiplayer.Networking.TransportLayers;

public enum NetworkChannel : byte
{
    GameState = 0,
    FileTransfer = 1,
    //Voice = 2, //future use, not implemented yet
}
