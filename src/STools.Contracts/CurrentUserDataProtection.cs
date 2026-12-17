using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace STools.Contracts;

internal static unsafe partial class CurrentUserDataProtection
{
    internal static byte[] Protect(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> entropy) =>
        Transform(plaintext, entropy, protect: true);

    internal static byte[] Unprotect(ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> entropy) =>
        Transform(ciphertext, entropy, protect: false);

    private static byte[] Transform(ReadOnlySpan<byte> data, ReadOnlySpan<byte> entropy, bool protect)
    {
        const uint uiForbidden = 1;
        byte empty = 0;
        fixed (byte* bytes = data, salt = entropy)
        {
            // CryptProtectData requires a valid input address even for an empty plaintext.
            Blob input = new() { Length = data.Length, Data = data.IsEmpty ? &empty : bytes };
            Blob optionalEntropy = new() { Length = entropy.Length, Data = salt };
            Blob output = default;
            try
            {
                int succeeded = protect
                    ? CryptProtectData(&input, null, &optionalEntropy, 0, 0, uiForbidden, &output)
                    : CryptUnprotectData(&input, null, &optionalEntropy, 0, 0, uiForbidden, &output);
                if (succeeded == 0) throw new CryptographicException(Marshal.GetLastPInvokeError());
                return new ReadOnlySpan<byte>(output.Data, output.Length).ToArray();
            }
            finally
            {
                if (output.Data != null)
                {
                    CryptographicOperations.ZeroMemory(new Span<byte>(output.Data, output.Length));
                    LocalFree(output.Data);
                }
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        internal int Length;
        internal byte* Data;
    }

    [LibraryImport("crypt32.dll", SetLastError = true)]
    private static partial int CryptProtectData(Blob* input, char* description, Blob* entropy,
        nint reserved, nint prompt, uint flags, Blob* output);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    private static partial int CryptUnprotectData(Blob* input, char** description, Blob* entropy,
        nint reserved, nint prompt, uint flags, Blob* output);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(void* memory);
}
