namespace CoCern.Contracts.Dashboard;

public sealed record CapturePin(int X, int Y, int Width, int Height, string Note);
public sealed record TaskCapture(string Id, string Author, DateTimeOffset CreatedAt, CapturePin[] Pins);
public sealed record CaptureUpload(byte[] Png, CapturePin[] Pins);
