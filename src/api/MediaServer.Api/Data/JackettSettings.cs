namespace MediaServer.Api.Data;

/// <summary>Operator-selected movie indexers. The credential itself stays in Hosty Core.</summary>
public sealed class JackettSettings
{
    public const int SingletonId = 1;
    public int Id { get; set; } = SingletonId;
    public required string BaseUrl { get; set; }
    public required string CredentialRevision { get; set; }
    public bool All { get; set; }
    public List<string> SelectedIds { get; set; } = [];
}
