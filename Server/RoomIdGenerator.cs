using System.Security.Cryptography;

namespace SpaceBattle.Server;

public sealed class ShortRoomIdGenerator : IRoomIdGenerator
{
    public const int DefaultLength = 6;

    public const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    private readonly int _length;

    public ShortRoomIdGenerator(int length = DefaultLength)
    {
        if (length <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        _length = length;
    }

    public string NextId()
    {
        var characters = new char[_length];
        for (var index = 0; index < _length; index++)
        {
            characters[index] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        }

        return new string(characters);
    }
}
