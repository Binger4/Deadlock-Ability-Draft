namespace AbilityDraft.Gameplay;

// Shared by the web exporter and both host plugins. The native profile is
// intentionally restricted to the server binary whose call sites were audited.
public static class GameplayBuild
{
    public const int GameBuild = 6842;
    public const string ServerSha256 = "FB0DE9A1D2789934C1310BDF56C6B8D762F1A864D806C0C5668DFF4C02F220BB";
    public const string DeadworksVersion = "0.6.3";
    public const string ApiSha256 = "0C5A8282E3E2D3D33E3DD268D95FB3891EE7005FF1B39B19F71F07B8F79E7E65";
}
