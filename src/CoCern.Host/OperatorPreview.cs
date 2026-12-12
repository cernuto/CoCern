using System.Security.Cryptography;
using System.Text.Json;
using CoCern.Domain;

namespace CoCern.Host;

/// <summary>Binds an offered change to its caller, exact selection and running hub. A preview grants no authority.</summary>
internal static class OperatorPreview
{
    private static readonly byte[] Key = RandomNumberGenerator.GetBytes(32);

    internal static string Id(RelayCaller caller, string tool, object selection)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            caller.PrincipalId, caller.AuthenticatedMachineId, actor = caller.ActingParticipant?.SessionId, tool, selection
        });
        return Convert.ToHexString(HMACSHA256.HashData(Key, bytes));
    }
}
