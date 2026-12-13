namespace Metriquee.NetCore.Internal;

/// <summary>A body as it is sent (masked and cut, or a short note) and its status (see <see cref="BodyCapture" />).</summary>
internal readonly record struct CapturedBody(string? Text, string? Status)
{
    public static readonly CapturedBody None = new(null, null);
}
