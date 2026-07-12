namespace RoslynNavigator.Responses;

// Status payloads stay as small named records (loading/error states, emitted before
// compact table output is meaningful). All tool result shapes moved to Compact
// header+rows form in Output.cs — keys declared once instead of per row.

public record StatusResponse(string State, string Message);