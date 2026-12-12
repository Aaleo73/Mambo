using System.Text;

namespace Mambo.Core.Contracts;

public static class LibrarySearchTerm
{
    public static string FromInput(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > 256)
            throw new AppException(new AppError(AppErrorKind.Contract, ErrorCodes.InvalidArgument, "搜索词不能超过 256 个字符。", false));
        return Normalize(text);
    }

    internal static string Normalize(string text)
    {
        var normalized = text.Normalize(NormalizationForm.FormKC);
        var result = new StringBuilder(normalized.Length);
        var separator = false;
        var previousHan = false;
        var previousDigit = false;
        foreach (var rune in normalized.EnumerateRunes())
        {
            if (!Rune.IsLetterOrDigit(rune)) { separator = result.Length != 0; continue; }
            var han = rune.Value is >= 0x3400 and <= 0x4DBF or >= 0x4E00 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF
                or >= 0x20000 and <= 0x2FA1F or >= 0x30000 and <= 0x3347F;
            var digit = Rune.IsDigit(rune);
            if (separator && !(previousHan && (han || digit) || previousDigit && han)) result.Append(' ');
            if (rune.IsBmp) result.Append((char)rune.Value);
            else result.Append(rune.ToString());
            previousHan = han;
            previousDigit = digit;
            separator = false;
        }
        return result.ToString();
    }
}
