using System.Security.Cryptography;
using LLMGateway.Core.Sync;

namespace LLMGateway.Infrastructure.Sync;

// A preflight result is deliberately NOT a Scope, Lease or publication capability.
// This stage only classifies the selection against the current transport and an already-fetched
// vault header; it never performs a request or emits a reusable unlocked key.
internal static class WebDavKeyLayoutPreflight
{
    internal enum Blocker { SelectionMismatch, VaultMismatch, VaultUnlockFailed, CredentialContextNotProven }
    internal static Blocker Inspect(WebDavSyncTransport transport,string selectedAddress,string configuredAccount,
        string selectedVault,VaultHeader? header,string passphrase)
    {
        if(!Uri.TryCreate(selectedAddress,UriKind.Absolute,out var uri) || uri.Scheme!="https" ||
           string.IsNullOrWhiteSpace(configuredAccount) || configuredAccount.Any(char.IsControl) ||
           !transport.MatchesKeyLayoutCandidate(selectedAddress,configuredAccount))
            return Blocker.SelectionMismatch;
        if(header==null || selectedVault!=header.SpaceId)return Blocker.VaultMismatch;
        try
        {
            if(SyncScopePolicy.ValidateSpaceId(selectedVault)!=selectedVault)return Blocker.VaultMismatch;
        }
        catch(ArgumentException){return Blocker.VaultMismatch;}
        try
        {
            var unlocked=SyncVaultCrypto.UnlockDataKey(header,passphrase);
            CryptographicOperations.ZeroMemory(unlocked);
        }
        catch(Exception e) when(e is CryptographicException or FormatException or ArgumentException)
        {return Blocker.VaultUnlockFailed;}
        // Existing WebDAV TestConnection only checks HTTP success; anonymous access can also
        // return 207. Configured NetworkCredential + knowledge of a vault passphrase do not
        // bind a response to the selected configuration generation. A verified configuration-level
        // credential context can suffice; no provider-independent whoami claim is required.
        return Blocker.CredentialContextNotProven;
    }
}
