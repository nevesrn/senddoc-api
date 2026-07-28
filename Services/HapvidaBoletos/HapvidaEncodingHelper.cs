using System.Text;

namespace SendDoc.Api.Services.HapvidaBoletos;

internal static class HapvidaEncodingHelper
{
    public static Encoding HapvidaFileEncoding => Encoding.GetEncoding(1252);

    public static Encoding DetectHapvidaInputEncoding(string path)
    {
        var bytes = File.ReadAllBytes(path);
        return DetectHapvidaInputEncoding(bytes);
    }

    public static Encoding DetectHapvidaInputEncoding(byte[] bytes)
    {
        if (bytes.Length == 0) return HapvidaFileEncoding;

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8;

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode;

        if (IsValidUtf8Bytes(bytes))
            return Encoding.UTF8;

        return HapvidaFileEncoding;
    }

    private static bool IsValidUtf8Bytes(byte[] bytes)
    {
        var i = 0;
        var hasMultiByte = false;

        while (i < bytes.Length)
        {
            var b = bytes[i];

            if (b <= 0x7F)
            {
                i++;
            }
            else if ((b & 0xE0) == 0xC0)
            {
                if (i + 1 >= bytes.Length) return false;
                if ((bytes[i + 1] & 0xC0) != 0x80) return false;
                hasMultiByte = true;
                i += 2;
            }
            else if ((b & 0xF0) == 0xE0)
            {
                if (i + 2 >= bytes.Length) return false;
                if ((bytes[i + 1] & 0xC0) != 0x80 || (bytes[i + 2] & 0xC0) != 0x80) return false;
                hasMultiByte = true;
                i += 3;
            }
            else if ((b & 0xF8) == 0xF0)
            {
                if (i + 3 >= bytes.Length) return false;
                if ((bytes[i + 1] & 0xC0) != 0x80 || (bytes[i + 2] & 0xC0) != 0x80 || (bytes[i + 3] & 0xC0) != 0x80)
                    return false;
                hasMultiByte = true;
                i += 4;
            }
            else
            {
                return false;
            }
        }

        return hasMultiByte;
    }
}
