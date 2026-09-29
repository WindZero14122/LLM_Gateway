using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace LLMGateway.Infrastructure;

/// <summary>Stored marker used when a provider exists before its API key is configured.</summary>
public static class ProviderApiKeyConstants
{
    public const string UnconfiguredMarker = "LLMGateway:provider-api-key-unconfigured:v1";
}

/// <summary>Reversible protection for provider credentials.</summary>
public interface IReversibleSecretProtector
{
    string Protect(string plaintext);

    string Unprotect(string protectedValue);
}

/// <summary>
/// Byte-oriented form of the reversible protection abstraction. This is useful
/// when a provider credential is not represented as text by a caller.
/// </summary>
public interface IBytesSecretProtector
{
    byte[] Protect(ReadOnlySpan<byte> plaintext);

    byte[] Unprotect(ReadOnlySpan<byte> protectedData);
}

/// <summary>Provider-key specific name for the generic protection contract.</summary>
public interface IProviderApiKeyProtector : IReversibleSecretProtector
{
}

/// <summary>
/// Windows Data Protection API (DPAPI) implementation. Secrets are bound to
/// the current Windows user and are represented as a versioned Base64 envelope.
/// No third-party package is required; the implementation calls crypt32.dll
/// directly.
/// </summary>
public class WindowsDpapiSecretProtector : IProviderApiKeyProtector, IBytesSecretProtector
{
    private const uint CryptProtectUiForbidden = 0x1;
    private const uint CryptProtectLocalMachine = 0x4;
    public const string EnvelopePrefix = "dpapi:v1:";

    private readonly bool _useLocalMachineScope;

    /// <param name="useLocalMachineScope">
    /// Defaults to <see langword="false"/> so a provider key cannot be
    /// decrypted by another Windows account on the same machine.
    /// </param>
    public WindowsDpapiSecretProtector(bool useLocalMachineScope = false)
    {
        _useLocalMachineScope = useLocalMachineScope;
    }

    public string Protect(string plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        if (plaintext.Length == 0)
        {
            throw new ArgumentException("A provider API key cannot be empty.", nameof(plaintext));
        }

        var plaintextBytes = Encoding.UTF8.GetBytes(plaintext);
        try
        {
            var protectedBytes = Protect(plaintextBytes);
            return EnvelopePrefix + Convert.ToBase64String(protectedBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintextBytes);
        }
    }

    public string Unprotect(string protectedValue)
    {
        ArgumentNullException.ThrowIfNull(protectedValue);
        if (!IsProtectedEnvelope(protectedValue))
        {
            throw new FormatException("The protected provider key has an unknown format.");
        }

        byte[] protectedBytes;
        try
        {
            protectedBytes = Convert.FromBase64String(protectedValue[EnvelopePrefix.Length..]);
        }
        catch (FormatException exception)
        {
            throw new FormatException("The protected provider key is not valid Base64.", exception);
        }

        var plaintextBytes = Unprotect(protectedBytes);
        try
        {
            return Encoding.UTF8.GetString(plaintextBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintextBytes);
        }
    }

    /// <summary>
    /// Validates the persisted DPAPI envelope without attempting decryption.
    /// Decryption is deliberately deferred until a provider request is made,
    /// while malformed/plaintext values are rejected at the persistence edge.
    /// </summary>
    public static bool IsProtectedEnvelope(string? protectedValue)
    {
        if (string.IsNullOrWhiteSpace(protectedValue) ||
            !protectedValue.StartsWith(EnvelopePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var encoded = protectedValue[EnvelopePrefix.Length..];
        if (encoded.Length == 0)
        {
            return false;
        }

        try
        {
            return Convert.FromBase64String(encoded).Length > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public byte[] Protect(ReadOnlySpan<byte> plaintext)
    {
        EnsureWindows();
        if (plaintext.IsEmpty)
        {
            throw new ArgumentException("A secret cannot be empty.", nameof(plaintext));
        }

        var input = IntPtr.Zero;
        var output = IntPtr.Zero;
        var outputLength = 0;
        try
        {
            input = Marshal.AllocHGlobal(plaintext.Length);
            Marshal.Copy(plaintext.ToArray(), 0, input, plaintext.Length);

            var inputBlob = new DataBlob
            {
                cbData = checked((uint)plaintext.Length),
                pbData = input,
            };

            var flags = CryptProtectUiForbidden |
                        (_useLocalMachineScope ? CryptProtectLocalMachine : 0);
            if (!CryptProtectData(
                    ref inputBlob,
                    null,
                    IntPtr.Zero,
                    null,
                    IntPtr.Zero,
                    flags,
                    out var outputBlob))
            {
                throw CreateCryptographicException("DPAPI encryption failed.");
            }

            output = outputBlob.pbData;
            if (output == IntPtr.Zero || outputBlob.cbData == 0)
            {
                throw new CryptographicException("DPAPI returned an empty protected value.");
            }

            outputLength = checked((int)outputBlob.cbData);
            var result = new byte[outputLength];
            Marshal.Copy(output, result, 0, result.Length);
            return result;
        }
        finally
        {
            if (input != IntPtr.Zero)
            {
                // The source buffer can contain the provider key. Clear it
                // before releasing unmanaged memory.
                ZeroMemory(input, plaintext.Length);
                Marshal.FreeHGlobal(input);
            }

            if (output != IntPtr.Zero)
            {
                if (outputLength > 0)
                {
                    ZeroMemory(output, outputLength);
                }
                LocalFree(output);
            }
        }
    }

    public byte[] Unprotect(ReadOnlySpan<byte> protectedData)
    {
        EnsureWindows();
        if (protectedData.IsEmpty)
        {
            throw new ArgumentException("Protected data cannot be empty.", nameof(protectedData));
        }

        var input = IntPtr.Zero;
        var output = IntPtr.Zero;
        var outputLength = 0;
        try
        {
            input = Marshal.AllocHGlobal(protectedData.Length);
            Marshal.Copy(protectedData.ToArray(), 0, input, protectedData.Length);

            var inputBlob = new DataBlob
            {
                cbData = checked((uint)protectedData.Length),
                pbData = input,
            };

            if (!CryptUnprotectData(
                    ref inputBlob,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    CryptProtectUiForbidden,
                    out var outputBlob))
            {
                throw CreateCryptographicException("DPAPI decryption failed.");
            }

            output = outputBlob.pbData;
            if (output == IntPtr.Zero || outputBlob.cbData == 0)
            {
                throw new CryptographicException("DPAPI returned an empty secret.");
            }

            outputLength = checked((int)outputBlob.cbData);
            var result = new byte[outputLength];
            Marshal.Copy(output, result, 0, result.Length);
            return result;
        }
        finally
        {
            if (input != IntPtr.Zero)
            {
                ZeroMemory(input, protectedData.Length);
                Marshal.FreeHGlobal(input);
            }

            if (output != IntPtr.Zero)
            {
                // The plaintext is owned by DPAPI. Clear it before LocalFree.
                // The returned managed copy is intentionally left to the caller.
                if (outputLength > 0)
                {
                    ZeroMemory(output, outputLength);
                }
                LocalFree(output);
            }
        }
    }

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows DPAPI is only available on Windows.");
        }
    }

    private static CryptographicException CreateCryptographicException(string message)
    {
        var error = Marshal.GetLastWin32Error();
        return new CryptographicException(
            string.Format(CultureInfo.InvariantCulture, "{0} (Win32 error {1}).", message, error),
            new Win32Exception(error));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public uint cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        string? szPromptStruct,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("kernel32.dll", EntryPoint = "RtlZeroMemory", ExactSpelling = true)]
    private static extern void ZeroMemory(IntPtr destination, int length);
}

/// <summary>Short alias for the Windows DPAPI implementation.</summary>
public sealed class DpapiSecretProtector : WindowsDpapiSecretProtector
{
    public DpapiSecretProtector(bool useLocalMachineScope = false)
        : base(useLocalMachineScope)
    {
    }
}
