using System.Text.Json;
using DeadworksManaged.Api;

namespace AbilityDraft.Gameplay;

public static class CompatibilityResources
{
    private static readonly Lazy<string[]> Resources = new(() =>
    {
        using var stream = typeof(CompatibilityResources).Assembly.GetManifestResourceStream("AbilityDraft.Gameplay.compatibility-resources.json")
            ?? throw new InvalidOperationException("Missing Ability Draft gameplay resource manifest. Rebuild the gameplay helper.");
        return JsonSerializer.Deserialize<string[]>(stream) ?? throw new InvalidOperationException("Invalid gameplay resource manifest.");
    });
    public static IReadOnlyList<string> Paths => Resources.Value;
    private static readonly Lazy<string[]> Donors = new(() =>
    {
        using var stream = typeof(CompatibilityResources).Assembly.GetManifestResourceStream("AbilityDraft.Gameplay.compatibility-heroes.json")
            ?? throw new InvalidOperationException("Missing Ability Draft donor hero manifest. Rebuild the gameplay helper.");
        return JsonSerializer.Deserialize<string[]>(stream) ?? throw new InvalidOperationException("Invalid gameplay donor hero manifest.");
    });
    public static IReadOnlyList<string> Heroes => Donors.Value;

    public static void PrecacheHeroes()
    {
        // The integrated host registers its authoritative hero catalogue. Web
        // exports need the same registration: abilities.vdata does not contain
        // every hero model, animation graph or native donor dependency.
        var count = 0;
        foreach (var key in Heroes)
            if (HeroTypeExtensions.TryParse(key, out var hero) && hero.GetHeroData() is { IsValid: true })
            {
                DeadworksManaged.Api.Precache.AddHero(hero);
                count++;
            }
        Console.WriteLine($"[AbilityDraft] Standalone gameplay precache registered {count} donor heroes before map load.");
    }
    public static void Precache()
    {
        // Hero precaching alone misses donor preview/projectile effects and
        // dependent abilities. Loading them during a cast can block the server on
        // CResourceSystem::BlockingLoadResourceByNameIntoJustInTimeManifest.
        foreach (var path in Paths) DeadworksManaged.Api.Precache.AddResource(path);
        Console.WriteLine($"[AbilityDraft] Explicit gameplay precache registered {Paths.Count} ability and dependent resources.");
    }
}
