using System.Numerics;

namespace Lensee.Host.Infrastructure;

public static class DocumentRecordCodes
{
    public static string Create(string prefix, Guid id)
    {
        const string alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        var value = new BigInteger(id.ToByteArray(), isUnsigned: true, isBigEndian: false);
        var characters = new char[26];
        for (var index = characters.Length - 1; index >= 0; index--)
        {
            characters[index] = alphabet[(int)(value & 31)];
            value >>= 5;
        }

        return $"{prefix}-{new string(characters)}";
    }
}
