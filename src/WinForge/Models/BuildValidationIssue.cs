namespace WinForge.Models;

public sealed record BuildValidationIssue(string Message, bool IsBlocking);
