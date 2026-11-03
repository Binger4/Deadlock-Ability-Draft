using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using abilitydraft.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace abilitydraft.Services;

public sealed class DraftPoolGenerator
{
    public List<HeroDefinition> GenerateHeroPool(ParsedDeadlockData data, DeadlockBanList bans, DraftRoomConfig config, int count)
    {
        var candidates = data.Heroes
            .Where(hero => !hero.Disabled && !hero.HeroLabs)
            .Where(hero => !IsHeroBanned(hero.Key, bans, config.CustomBans))
            .Where(hero => hero.DraftableAbilityKeys().All(ability => data.Abilities.Any(item => item.Key == ability)))
            .ToList();

        if (candidates.Count < count)
        {
            candidates = data.Heroes
                .Where(hero => !IsHeroBanned(hero.Key, bans, config.CustomBans))
                .ToList();
        }

        return candidates.OrderBy(_ => RandomNumberGenerator.GetInt32(int.MaxValue)).Take(count).ToList();
    }

    public List<DraftAbilityPoolItem> GenerateAbilityPool(IReadOnlyCollection<HeroDefinition> heroes, ParsedDeadlockData data, DeadlockBanList bans, DraftRoomConfig config, List<string> warnings)
    {
        var draftHeroKeys = heroes.Select(hero => hero.Key).ToHashSet(StringComparer.Ordinal);
        var pool = new List<DraftAbilityPoolItem>();
        var used = new HashSet<string>(StringComparer.Ordinal);

        foreach (var hero in heroes)
        {
            foreach (var abilityKey in hero.DraftableAbilityKeys())
            {
                var ability = data.Abilities.FirstOrDefault(item => item.Key == abilityKey);
                if (ability is null)
                {
                    warnings.Add($"Ability '{abilityKey}' from hero '{hero.Key}' was not found and was skipped.");
                    continue;
                }

                if (!IsAbilityBanned(ability, bans, config.CustomBans, data))
                {
                    AddPoolItem(ability.Key, ability.Key, hero.Key, false, string.Empty);
                    continue;
                }

                var replacement = FindReplacementAbility(data, bans, config, draftHeroKeys, used, ability.PickKind)
                                  ?? FindReplacementAbility(data, bans, config, draftHeroKeys, used, null);
                if (replacement is null)
                {
                    warnings.Add($"Banned ability '{ability.Key}' from '{hero.Key}' could not be replaced.");
                    continue;
                }

                var sameType = replacement.PickKind == ability.PickKind;
                if (!sameType)
                {
                    warnings.Add($"Replacement for banned ability '{ability.Key}' could not preserve type. Used '{replacement.Key}'.");
                }

                AddPoolItem(replacement.Key, ability.Key, replacement.SourceHeroKey, true, $"Banned ability replacement for {ability.Key}");
            }
        }

        return pool;

        void AddPoolItem(string key, string originalKey, string sourceHeroKey, bool replacement, string reason)
        {
            if (!used.Add(key))
            {
                return;
            }

            pool.Add(new DraftAbilityPoolItem
            {
                AbilityKey = key,
                OriginalAbilityKey = originalKey,
                SourceHeroKey = sourceHeroKey,
                IsReplacement = replacement,
                ReplacementReason = reason
            });
        }
    }

    public static bool IsAbilityBanned(AbilityDefinition ability, DeadlockBanList bans, ParsedDeadlockData? data = null)
    {
        return IsAbilityBanned(ability, bans, null, data);
    }

    public static bool IsAbilityBanned(AbilityDefinition ability, DeadlockBanList globalBans, DeadlockBanList? customBans, ParsedDeadlockData? data = null)
    {
        var autoBanned = IsAbilityAutoBanned(ability, data);
        if (customBans?.UnbannedAbilities.Contains(ability.Key) == true && !autoBanned)
        {
            return false;
        }

        if (customBans?.BannedAbilities.Contains(ability.Key) == true)
        {
            return true;
        }

        if (globalBans.UnbannedAbilities.Contains(ability.Key) && !autoBanned)
        {
            return false;
        }

        if (globalBans.BannedAbilities.Contains(ability.Key))
        {
            return true;
        }

        if (autoBanned)
        {
            return true;
        }

        return IsHeroBanned(ability.SourceHeroKey, globalBans, customBans);
    }

    public static bool IsHeroBanned(string heroKey, DeadlockBanList globalBans, DeadlockBanList? customBans = null)
    {
        if (customBans?.UnbannedHeroes.Contains(heroKey) == true)
        {
            return false;
        }

        return customBans?.BannedHeroes.Contains(heroKey) == true ||
               globalBans.BannedHeroes.Contains(heroKey);
    }

    public static bool IsAbilityAutoBanned(AbilityDefinition ability, ParsedDeadlockData? data = null)
    {
        if (string.IsNullOrWhiteSpace(ability.SourceHeroKey) ||
            ability.SourceHeroKey.Equals("unknown", StringComparison.OrdinalIgnoreCase) ||
            ability.SourceHeroName.Equals("unknown", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return data is not null && !data.Heroes.Any(hero => string.Equals(hero.Key, ability.SourceHeroKey, StringComparison.Ordinal));
    }

    private static AbilityDefinition? FindReplacementAbility(
        ParsedDeadlockData data,
        DeadlockBanList bans,
        DraftRoomConfig config,
        HashSet<string> draftHeroKeys,
        HashSet<string> used,
        DraftPickKind? preferredKind)
    {
        return data.Abilities
            .Where(ability => ability.PickKind is DraftPickKind.RegularAbility or DraftPickKind.UltimateAbility)
            .Where(ability => preferredKind is null || ability.PickKind == preferredKind)
            .Where(ability => !draftHeroKeys.Contains(ability.SourceHeroKey))
            .Where(ability => !used.Contains(ability.Key))
            .Where(ability => !IsAbilityBanned(ability, bans, config.CustomBans, data))
            .OrderBy(_ => RandomNumberGenerator.GetInt32(int.MaxValue))
            .FirstOrDefault();
    }
}

public sealed class DraftTurnService
{
    public List<DraftTurn> BuildTurnOrder(DraftRoom room)
    {
        var turns = new List<DraftTurn>();
        var mode = EffectiveDraftMode(room.Config);
        var customOrder = room.Config.DraftMode == DraftMode.Custom;
        List<int> RoundSlots(int roundNumber) => customOrder
            ? CustomRoundSlotNumbers(room, roundNumber)
            : SnakeTeamSlotNumbers(room, roundNumber);

        switch (mode)
        {
            case DraftMode.FreePick:
                var totalRounds = 1 + room.Config.RegularAbilityPicksPerPlayer + room.Config.UltimatePicksPerPlayer;
                for (var round = 1; round <= totalRounds; round++)
                {
                    turns.AddRange(RoundSlots(round).Select(slot => new DraftTurn(slot, DraftPickKind.Any, round)));
                }
                break;
            case DraftMode.Classic:
                turns.AddRange(RoundSlots(1).Select(slot => new DraftTurn(slot, DraftPickKind.Hero, 1)));
                var roundIndex = 2;
                for (var i = 0; i < room.Config.RegularAbilityPicksPerPlayer; i++, roundIndex++)
                {
                    var pickKind = room.Config.FlexibleUltimateSlots ? DraftPickKind.AnyAbility : DraftPickKind.RegularAbility;
                    turns.AddRange(RoundSlots(roundIndex).Select(slot => new DraftTurn(slot, pickKind, roundIndex)));
                }

                for (var i = 0; i < room.Config.UltimatePicksPerPlayer; i++, roundIndex++)
                {
                    turns.AddRange(RoundSlots(roundIndex).Select(slot => new DraftTurn(slot, DraftPickKind.UltimateAbility, roundIndex)));
                }
                break;
            case DraftMode.RandomHero:
                var abilityRound = 1;
                var abilityRounds = room.Config.RegularAbilityPicksPerPlayer + room.Config.UltimatePicksPerPlayer;
                for (var i = 0; i < abilityRounds; i++, abilityRound++)
                {
                    turns.AddRange(RoundSlots(abilityRound).Select(slot => new DraftTurn(slot, DraftPickKind.AnyAbility, abilityRound)));
                }
                break;
        }

        return turns;
    }

    public static DraftMode EffectiveDraftMode(DraftRoomConfig config) =>
        config.DraftMode == DraftMode.Custom
            ? NormalizeCustomBaseDraftMode(config.CustomBaseDraftMode)
            : config.DraftMode;

    private static DraftMode NormalizeCustomBaseDraftMode(DraftMode mode) =>
        mode is DraftMode.Classic or DraftMode.RandomHero ? mode : DraftMode.FreePick;

    public static IEnumerable<DraftPlayerSlot> ActiveSlots(DraftRoom room) =>
        room.Players.Where(slot => slot.IsClaimed);

    private static List<int> SnakeTeamSlotNumbers(DraftRoom room, int roundNumber)
    {
        var hiddenKing = ActiveSlots(room)
            .Where(slot => slot.Team == DeadlockTeam.HiddenKing)
            .OrderBy(slot => slot.TeamIndex())
            .Select(slot => slot.SlotNumber)
            .ToList();
        var archmother = ActiveSlots(room)
            .Where(slot => slot.Team == DeadlockTeam.Archmother)
            .OrderBy(slot => slot.TeamIndex())
            .Select(slot => slot.SlotNumber)
            .ToList();
        var reverse = roundNumber % 2 == 0;
        if (reverse)
        {
            hiddenKing.Reverse();
            archmother.Reverse();
        }

        var ordered = new List<int>();
        var max = Math.Max(hiddenKing.Count, archmother.Count);
        for (var i = 0; i < max; i++)
        {
            if (!reverse && i < hiddenKing.Count)
            {
                ordered.Add(hiddenKing[i]);
            }

            if (i < archmother.Count)
            {
                ordered.Add(archmother[i]);
            }

            if (reverse && i < hiddenKing.Count)
            {
                ordered.Add(hiddenKing[i]);
            }
        }

        return ordered;
    }

    private static List<int> CustomRoundSlotNumbers(DraftRoom room, int roundNumber)
    {
        return room.Config.PickOrder switch
        {
            DraftPickOrder.AlternatingTeamsForward => AlternatingTeamSlotNumbers(room, reverse: false),
            DraftPickOrder.RandomPlayerEachRound => ActiveSlots(room)
                .Select(slot => slot.SlotNumber)
                .OrderBy(_ => RandomNumberGenerator.GetInt32(int.MaxValue))
                .ToList(),
            DraftPickOrder.FixedLobbyOrder => ActiveSlots(room)
                .OrderBy(slot => slot.SlotNumber)
                .Select(slot => slot.SlotNumber)
                .ToList(),
            DraftPickOrder.HiddenKingFirst => TeamFirstSlotNumbers(room, DeadlockTeam.HiddenKing),
            DraftPickOrder.ArchmotherFirst => TeamFirstSlotNumbers(room, DeadlockTeam.Archmother),
            _ => SnakeTeamSlotNumbers(room, roundNumber)
        };
    }

    private static List<int> AlternatingTeamSlotNumbers(DraftRoom room, bool reverse)
    {
        var hiddenKing = TeamSlotNumbers(room, DeadlockTeam.HiddenKing);
        var archmother = TeamSlotNumbers(room, DeadlockTeam.Archmother);
        if (reverse)
        {
            hiddenKing.Reverse();
            archmother.Reverse();
        }

        var ordered = new List<int>();
        var max = Math.Max(hiddenKing.Count, archmother.Count);
        for (var i = 0; i < max; i++)
        {
            if (!reverse && i < hiddenKing.Count)
            {
                ordered.Add(hiddenKing[i]);
            }

            if (i < archmother.Count)
            {
                ordered.Add(archmother[i]);
            }

            if (reverse && i < hiddenKing.Count)
            {
                ordered.Add(hiddenKing[i]);
            }
        }

        return ordered;
    }

    private static List<int> TeamFirstSlotNumbers(DraftRoom room, DeadlockTeam firstTeam)
    {
        var secondTeam = firstTeam == DeadlockTeam.HiddenKing ? DeadlockTeam.Archmother : DeadlockTeam.HiddenKing;
        return TeamSlotNumbers(room, firstTeam)
            .Concat(TeamSlotNumbers(room, secondTeam))
            .ToList();
    }

    private static List<int> TeamSlotNumbers(DraftRoom room, DeadlockTeam team) =>
        ActiveSlots(room)
            .Where(slot => slot.Team == team)
            .OrderBy(slot => slot.TeamIndex())
            .Select(slot => slot.SlotNumber)
            .ToList();
}

public sealed class AbilityAssignmentService
{
    public void ApplyHeroPick(DraftRoom room, DraftPlayerSlot slot, HeroDefinition hero)
    {
        slot.HeroKey = hero.Key;
        slot.Loadout.Weapon = hero.WeaponAbility;
        room.PickedHeroKeys.Add(hero.Key);
    }

    public void ApplyAbilityPick(DraftRoom room, DraftPlayerSlot slot, AbilityDefinition ability)
    {
        if (room.Config.FlexibleUltimateSlots)
        {
            PlaceRegularAbility(slot.Loadout.RegularAbilities, ability.Key, room.Config.RequiredAbilitySlots);
            room.PickedAbilityKeys.Add(ability.Key);
            return;
        }

        if (ability.PickKind == DraftPickKind.UltimateAbility)
        {
            slot.Loadout.Ultimate = ability.Key;
        }
        else
        {
            PlaceRegularAbility(slot.Loadout.RegularAbilities, ability.Key, room.Config.RegularAbilityPicksPerPlayer);
        }

        room.PickedAbilityKeys.Add(ability.Key);
    }

    public List<string> ValidateFinalDraft(DraftRoom room)
    {
        var messages = new List<string>();
        var heroKeys = room.DeadlockData.Heroes.Select(hero => hero.Key).ToHashSet(StringComparer.Ordinal);
        var abilityKeys = room.DeadlockData.Abilities.Select(ability => ability.Key).ToHashSet(StringComparer.Ordinal);

        foreach (var player in DraftTurnService.ActiveSlots(room))
        {
            if (string.IsNullOrWhiteSpace(player.HeroKey) || !heroKeys.Contains(player.HeroKey))
            {
                messages.Add($"Player {player.SlotNumber}: missing or invalid hero.");
            }

            if (DraftPoolGenerator.IsHeroBanned(player.HeroKey ?? string.Empty, room.Bans, room.Config.CustomBans))
            {
                messages.Add($"Player {player.SlotNumber}: hero '{player.HeroKey}' is banned.");
            }

            if (room.Config.FlexibleUltimateSlots)
            {
                if (CountRegularAbilities(player.Loadout.RegularAbilities) != room.Config.RequiredAbilitySlots)
                {
                    messages.Add($"Player {player.SlotNumber}: expected {room.Config.RequiredAbilitySlots} ability slots.");
                }

                var ultimateCount = player.Loadout.RegularAbilities
                    .Where(key => !string.IsNullOrWhiteSpace(key))
                    .Select(key => room.DeadlockData.Abilities.FirstOrDefault(ability => ability.Key == key))
                    .Count(ability => ability?.PickKind == DraftPickKind.UltimateAbility);
                if (ultimateCount < room.Config.UltimatePicksPerPlayer)
                {
                    messages.Add($"Player {player.SlotNumber}: expected at least {room.Config.UltimatePicksPerPlayer} ultimate ability pick.");
                }
            }
            else
            {
                if (CountRegularAbilities(player.Loadout.RegularAbilities) != room.Config.RegularAbilityPicksPerPlayer)
                {
                    messages.Add($"Player {player.SlotNumber}: expected {room.Config.RegularAbilityPicksPerPlayer} regular abilities.");
                }

                if (room.Config.UltimatePicksPerPlayer > 0 && string.IsNullOrWhiteSpace(player.Loadout.Ultimate))
                {
                    messages.Add($"Player {player.SlotNumber}: missing ultimate.");
                }
            }

            foreach (var abilityKey in player.Loadout.PickedAbilityKeys())
            {
                if (!abilityKeys.Contains(abilityKey))
                {
                    messages.Add($"Player {player.SlotNumber}: ability '{abilityKey}' is not in abilities.vdata.");
                    continue;
                }

                var ability = room.DeadlockData.Abilities.First(item => item.Key == abilityKey);
                if (DraftPoolGenerator.IsAbilityBanned(ability, room.Bans, room.Config.CustomBans, room.DeadlockData))
                {
                    messages.Add($"Player {player.SlotNumber}: ability '{abilityKey}' is banned.");
                }
            }
        }

        foreach (var duplicate in DraftTurnService.ActiveSlots(room)
                     .Select(player => player.HeroKey ?? string.Empty)
                     .Where(key => !string.IsNullOrWhiteSpace(key))
                     .GroupBy(key => key, StringComparer.Ordinal)
                     .Where(group => group.Count() > 1))
        {
            messages.Add($"Duplicate hero '{duplicate.Key}' is picked {duplicate.Count()} times.");
        }

        if (!room.Config.AllowDuplicateAbilities)
        {
            foreach (var duplicate in DraftTurnService.ActiveSlots(room).SelectMany(player => player.Loadout.RegularAbilities.Append(player.Loadout.Ultimate ?? string.Empty))
                         .Where(key => !string.IsNullOrWhiteSpace(key))
                         .GroupBy(key => key, StringComparer.Ordinal)
                         .Where(group => group.Count() > 1))
            {
                messages.Add($"Duplicate ability '{duplicate.Key}' is picked {duplicate.Count()} times.");
            }
        }

        foreach (var pickedAbility in DraftTurnService.ActiveSlots(room).SelectMany(player => player.Loadout.PickedAbilityKeys()).Distinct(StringComparer.Ordinal))
        {
            var ability = room.DeadlockData.Abilities.FirstOrDefault(item => item.Key == pickedAbility);
            if (ability is null)
            {
                continue;
            }

            messages.AddRange(ability.Warnings.Select(warning => $"{ability.DisplayName}: {warning}"));
        }

        if (!room.DeadlockData.HasLocalisation)
        {
            messages.Add("Localisation missing: generated files still work with internal keys, but UI display names are fallback names.");
        }

        room.ValidationMessages.Clear();
        room.ValidationMessages.AddRange(messages);
        return messages;
    }

    private static int CountRegularAbilities(IEnumerable<string> abilities) =>
        abilities.Count(ability => !string.IsNullOrWhiteSpace(ability));

    private static void PlaceRegularAbility(List<string> abilities, string key, int maxRegularSlots)
    {
        EnsureRegularSlotCapacity(abilities, maxRegularSlots);
        var emptyIndex = abilities.FindIndex(ability => string.IsNullOrWhiteSpace(ability));
        if (emptyIndex < 0)
        {
            throw new InvalidOperationException("This slot already has all regular abilities.");
        }

        abilities[emptyIndex] = key;
    }

    private static void EnsureRegularSlotCapacity(List<string> abilities, int maxRegularSlots)
    {
        while (abilities.Count < maxRegularSlots)
        {
            abilities.Add(string.Empty);
        }

        if (abilities.Count > maxRegularSlots)
        {
            abilities.RemoveRange(maxRegularSlots, abilities.Count - maxRegularSlots);
        }
    }
}

public sealed class DraftRoomService(
    ServerDeadlockDataService dataService,
    DraftPoolGenerator draftPoolGenerator,
    DraftTurnService draftTurnService,
    AbilityAssignmentService abilityAssignmentService,
    ModFileGenerator modFileGenerator,
    ZipExportService zipExportService,
    DeadPackerService deadPackerService,
    DraftStatsService draftStatsService,
    IOptions<DraftTimingOptions> timingOptions,
    abilitydraft.Services.InGame.GameNodeCoordinator? gameNodes = null)
{
    private readonly ConcurrentDictionary<string, DraftRoom> _rooms = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Timer> _roomTimers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _playerNotices = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _roomNotices = new(StringComparer.OrdinalIgnoreCase);

    public event Action<string>? RoomChanged;

    private const string PickConfirmSound = "/sounds/pick-confirm.mp3";
    private const string TurnStartSound = "/sounds/turn-start.mp3";
    private const string TimerWarningSound = "/sounds/timer-warning.mp3";
    private const string DraftStartSound = "/sounds/draft-start.mp3";
    private const string AutoPickSound = "/sounds/auto-pick.mp3";
    private const int MaxChatMessageLength = 300;
    private static readonly DeadlockTeam[] PlayerTeams = [DeadlockTeam.HiddenKing, DeadlockTeam.Archmother];

    public DraftRoom? GetRoom(string code) => _rooms.TryGetValue(NormalizeCode(code), out var room) ? room : null;

    public IReadOnlyList<ActiveDraftStatsRecord> GetActiveDraftStats()
    {
        var records = new List<ActiveDraftStatsRecord>();
        foreach (var room in _rooms.Values)
        {
            lock (room)
            {
                if (room.Status != DraftRoomStatus.Drafting)
                {
                    continue;
                }

                records.Add(new ActiveDraftStatsRecord(
                    room.IsPublicQueue ? "none" : HostName(room),
                    room.Code,
                    DraftTurnService.ActiveSlots(room).Count(),
                    SpectatorClients(room).Count(),
                    DraftModeLabel(room.Config.DraftMode),
                    room.Config.AllowEmptySlotsAsBots,
                    room.Config.DisableChat,
                    StatsParticipants(room),
                    SpectatorClients(room)
                        .OrderBy(client => client.DisplayName, StringComparer.OrdinalIgnoreCase)
                        .Select(client => client.DisplayName)
                        .ToList(), room.Source));
            }
        }

        return records
            .OrderBy(record => record.DraftCode, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public string? GetNotice(string code, string? playerId)
    {
        var normalizedCode = NormalizeCode(code);
        if (!string.IsNullOrWhiteSpace(playerId) &&
            _playerNotices.TryGetValue($"{normalizedCode}:{playerId}", out var playerNotice))
        {
            return playerNotice;
        }

        return _roomNotices.TryGetValue(normalizedCode, out var roomNotice) ? roomNotice : null;
    }

    public int CleanupExpiredRooms(TimeSpan maxAge)
    {
        var cutoffUtc = DateTime.UtcNow - maxAge;
        var removed = 0;
        foreach (var (code, room) in _rooms.ToArray())
        {
            if (room.CreatedUtc > cutoffUtc)
            {
                continue;
            }

            if (_rooms.TryRemove(code, out _))
            {
                if (_roomTimers.TryRemove(code, out var timer))
                {
                    timer.Dispose();
                }

                removed++;
            }
        }

        return removed;
    }

    public JoinRoomResult CreateRoom(string roomName, string hostName, DeadlockTeam hostTeam, DraftRoomConfig config, string? gameNodeId = null)
    {
        if (gameNodeId is not null) gameNodes?.RequireAvailable(gameNodeId);
        var snapshot = dataService.Current;
        if (snapshot.Data is null)
        {
            throw new InvalidOperationException(snapshot.Errors.FirstOrDefault() ?? "Deadlock data is not loaded. Add files to Data/Deadlock and reload.");
        }

        if (string.IsNullOrWhiteSpace(hostName))
        {
            throw new InvalidOperationException("Enter your name before creating a room.");
        }

        var code = GenerateRoomCode();
        var defaultTiming = timingOptions.Value;
        var room = new DraftRoom
        {
            Code = code,
            GameNodeId = abilitydraft.Services.InGame.GameNodeCoordinator.NormalizeNodeId(gameNodeId),
            Name = string.IsNullOrWhiteSpace(roomName) ? "Deadlock Ability Draft" : roomName.Trim(),
            DeadlockData = snapshot.Data,
            Bans = snapshot.Bans
        };
        ApplyRoomConfig(room.Config, config, snapshot.Data, defaultTiming);

        _rooms[code] = room;
        var result = AddClient(room, hostName, hostTeam, isHost: true);
        Notify(code);
        return result;
    }

    public JoinRoomResult JoinRoom(string code, string playerName, DeadlockTeam team)
    {
        var room = GetRequiredRoom(code);
        lock (room)
        {
            if (room.Status != DraftRoomStatus.Lobby)
            {
                if (team == DeadlockTeam.Spectator)
                {
                    var spectatorResult = AddClient(room, playerName, DeadlockTeam.Spectator, isHost: false);
                    Notify(room.Code);
                    return spectatorResult;
                }

                var reconnectResult = ReconnectStartedDraft(room, playerName);
                Notify(room.Code);
                return reconnectResult;
            }

            var result = AddClient(room, playerName, team, isHost: false);
            Notify(room.Code);
            return result;
        }
    }

    public void ChangeTeam(string code, string playerId, DeadlockTeam team)
    {
        var room = GetRequiredRoom(code);
        lock (room)
        {
            if (room.Status != DraftRoomStatus.Lobby)
            {
                throw new InvalidOperationException("Teams can only be changed before the draft starts.");
            }

            var client = GetClient(room, playerId);
            if (client.Team == team)
            {
                return;
            }

            if (client.Team == DeadlockTeam.Spectator || team == DeadlockTeam.Spectator)
            {
                throw new InvalidOperationException("Spectators must join through the spectator join flow.");
            }

            if (team == DeadlockTeam.Console)
            {
                throw new InvalidOperationException("Invalid team.");
            }

            if (IsPlayerTeam(team) &&
                PlayerClients(room).Count(client => client.PlayerId != playerId) >= Math.Max(1, room.Config.MaxPlayers <= 0 ? 12 : room.Config.MaxPlayers))
            {
                throw new InvalidOperationException($"This room already has the max player count ({room.Config.MaxPlayers}).");
            }

            if (IsPlayerTeam(team) &&
                room.Clients.Count(item => item.PlayerId != playerId && item.Team == team) >= TeamCapacity(room.Config, team))
            {
                throw new InvalidOperationException($"{TeamName(team)} already has {TeamCapacity(room.Config, team)} players.");
            }

            client.Team = team;
            client.IsReady = team == DeadlockTeam.Spectator;
            client.LastSeenUtc = DateTime.UtcNow;
        }

        Notify(room.Code);
    }

    public void UpdateRoomConfig(string code, string playerId, DraftRoomConfig config)
    {
        var room = GetRequiredRoom(code);
        lock (room)
        {
            EnsureHost(room, playerId);
            if (room.Status != DraftRoomStatus.Lobby)
            {
                throw new InvalidOperationException("Room settings can only be changed before the draft starts.");
            }

            if (room.InGameManaged) abilitydraft.Services.InGame.InGameRoomAdapter.ValidateRuntimeConfig(config);
            ApplyRoomConfig(room.Config, config, room.DeadlockData, timingOptions.Value, room.Clients);
        }

        Notify(room.Code);
    }

    public void SetReady(string code, string playerId, bool ready)
    {
        var room = GetRequiredRoom(code);
        lock (room)
        {
            var client = GetClient(room, playerId);
            if (client.Team == DeadlockTeam.Spectator)
            {
                throw new InvalidOperationException("Spectators do not ready up.");
            }

            client.IsReady = ready;
            client.LastSeenUtc = DateTime.UtcNow;
            if (client.SlotNumber is not null)
            {
                var slot = room.Players.FirstOrDefault(item => item.SlotNumber == client.SlotNumber);
                if (slot is not null)
                {
                    slot.IsReady = ready;
                    slot.LastSeenUtc = DateTime.UtcNow;
                }
            }
        }

        Notify(room.Code);
    }

    public void SendChatMessage(string code, string playerId, DraftChatScope scope, string message)
    {
        var room = GetRequiredRoom(code);
        lock (room)
        {
            var client = GetClient(room, playerId);
            AddChatMessage(room, client, scope, message, isQuick: false);
        }

        Notify(room.Code);
    }

    public void SendQuickChat(string code, string playerId, string pickedKey, DraftQuickChatAction action)
    {
        var room = GetRequiredRoom(code);
        lock (room)
        {
            var client = GetClient(room, playerId);
            if (client.Team == DeadlockTeam.Spectator && action == DraftQuickChatAction.WantThis)
            {
                throw new InvalidOperationException("Spectators can only recommend picks.");
            }

            var itemName = QuickChatItemName(room, pickedKey);
            var text = action == DraftQuickChatAction.Recommend
                ? $"I recommend picking {itemName}"
                : $"I want to pick {itemName}";
            AddChatMessage(room, client, client.Team == DeadlockTeam.Spectator ? DraftChatScope.Spectators : DraftChatScope.Allies, text, isQuick: true);
        }

        Notify(room.Code);
    }

    public void SendConsoleMessage(string code, string message)
    {
        var room = GetRequiredRoom(code);
        lock (room)
        {
            AddConsoleChatMessage(room, message);
        }

        Notify(room.Code);
    }

    public void KickPlayer(string code, string hostPlayerId, string targetPlayerId)
    {
        var room = GetRequiredRoom(code);
        var notifyCode = room.Code;
        lock (room)
        {
            EnsureHost(room, hostPlayerId);
            if (string.Equals(hostPlayerId, targetPlayerId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The host cannot kick themselves.");
            }

            var client = room.Clients.FirstOrDefault(item => item.PlayerId == targetPlayerId)
                         ?? throw new InvalidOperationException("Player is no longer in this room.");

            RemoveClientFromRoom(room, client, "You were removed from the draft by the host.", wasKicked: true);
        }

        Notify(notifyCode);
    }

    public void CancelDraft(string code, string hostPlayerId)
    {
        var normalizedCode = NormalizeCode(code);
        var room = GetRequiredRoom(normalizedCode);
        lock (room)
        {
            EnsureHost(room, hostPlayerId);
            if (room.Status != DraftRoomStatus.Lobby)
            {
                throw new InvalidOperationException("The draft can only be cancelled before it starts.");
            }

            _roomNotices[room.Code] = "The draft was cancelled by the host.";
            foreach (var client in room.Clients)
            {
                _playerNotices[$"{room.Code}:{client.PlayerId}"] = "The draft was cancelled by the host.";
            }
        }

        _rooms.TryRemove(normalizedCode, out _);
        StopRoomTimer(normalizedCode);
        try
        {
            deadPackerService.DeleteRoomCache(normalizedCode);
        }
        catch
        {
        }
        Notify(normalizedCode);
    }

    public void MarkPlayerConnected(string code, string? playerId, bool inGame = false)
    {
        if (string.IsNullOrWhiteSpace(playerId))
        {
            return;
        }

        var room = GetRoom(code);
        if (room is null)
        {
            return;
        }

        var changed = false;
        lock (room)
        {
            var client = room.Clients.FirstOrDefault(item => item.PlayerId == playerId);
            if (client is null)
            {
                return;
            }

            if (inGame) client.IsInGameConnected = true;
            else client.IsBrowserConnected = true;
            client.LastSeenUtc = DateTime.UtcNow;
            if (!client.IsConnected)
            {
                client.IsConnected = true;
                changed = true;
            }

            if (client.SlotNumber is not null)
            {
                var slot = room.Players.FirstOrDefault(item => item.SlotNumber == client.SlotNumber);
                if (slot is not null)
                {
                    slot.LastSeenUtc = DateTime.UtcNow;
                    if (slot.IsDisconnected)
                    {
                        slot.IsDisconnected = false;
                        changed = true;
                    }
                }
            }
        }

        if (changed)
        {
            Notify(room.Code);
        }
    }

    public void MarkPlayerDisconnected(string code, string? playerId, bool inGame = false)
    {
        if (string.IsNullOrWhiteSpace(playerId))
        {
            return;
        }

        var room = GetRoom(code);
        if (room is null)
        {
            return;
        }

        var shouldNotify = false;
        lock (room)
        {
            var client = room.Clients.FirstOrDefault(item => item.PlayerId == playerId);
            if (client is null)
            {
                return;
            }

            if (inGame) client.IsInGameConnected = false;
            else client.IsBrowserConnected = false;
            if (client.IsBrowserConnected || client.IsInGameConnected) return;

            if (room.Status == DraftRoomStatus.Lobby && !room.InGameManaged)
            {
                RemoveClientFromRoom(room, client, null, wasKicked: false);
                shouldNotify = true;
            }
            else
            {
                client.IsConnected = false;
                if (client.Team == DeadlockTeam.Spectator)
                {
                    shouldNotify = true;
                }

                if (client.SlotNumber is not null)
                {
                    var slot = room.Players.FirstOrDefault(item => item.SlotNumber == client.SlotNumber);
                    if (slot is not null)
                    {
                        slot.IsDisconnected = true;
                        slot.LastSeenUtc = null;
                        shouldNotify = true;
                        if (room.Status == DraftRoomStatus.Drafting &&
                            room.TimerPhase == DraftTimerPhase.Picking &&
                            room.CurrentTurn?.SlotNumber == slot.SlotNumber)
                        {
                            AutoPick(room);
                        }
                    }
                }
            }
        }

        if (shouldNotify)
        {
            Notify(room.Code);
        }
    }

    // Explicit game abandonment invalidates the old browser participant as well as its transport.
    public void AbandonInGameParticipant(string code, string playerId)
    {
        var room = GetRequiredRoom(code);
        lock (room)
        {
            var client = room.Clients.SingleOrDefault(c => c.PlayerId == playerId);
            if (client?.SteamId64 is null) throw new InvalidOperationException("No game participant to abandon.");
            var wasHost = client.IsHost;
            RemoveClientFromRoom(room, client, "You abandoned this draft or match.", wasKicked: true);
            if (wasHost && room.Clients.FirstOrDefault(c => IsPlayerTeam(c.Team)) is { } next)
            {
                next.IsHost = true;
                foreach (var slot in room.Players) slot.IsHost = slot.PlayerId == next.PlayerId;
            }
        }
        Notify(room.Code);
    }

    public void CloseInGameRoom(string code, string message)
    {
        var room = GetRoom(code);
        if (room is null) return;
        lock (room)
        {
            if (!room.InGameManaged) return;
            _roomNotices[room.Code] = message;
            foreach (var client in room.Clients) _playerNotices[$"{room.Code}:{client.PlayerId}"] = message;
            _rooms.TryRemove(room.Code, out _);
            StopRoomTimer(room.Code);
        }
        Notify(room.Code);
    }

    public void StartDraft(string code, string playerId)
    {
        var room = GetRequiredRoom(code);
        lock (room)
        {
            EnsureHost(room, playerId);
            if (room.Status != DraftRoomStatus.Lobby)
            {
                throw new InvalidOperationException("Draft already started.");
            }

            if (room.InGameManaged) abilitydraft.Services.InGame.InGameRoomAdapter.ValidateRuntimeConfig(room.Config);

            var playerClients = PlayerClients(room).ToList();
            if (playerClients.Count == 0)
            {
                throw new InvalidOperationException("At least one player must join before starting.");
            }

            var emptyName = playerClients.FirstOrDefault(client => string.IsNullOrWhiteSpace(client.DisplayName));
            if (emptyName is not null)
            {
                throw new InvalidOperationException("Every joined player must have a display name before the draft starts.");
            }

            if (room.Config.DraftMode == DraftMode.Custom)
            {
                ValidateRoomStartConfig(room);
                ApplyTeamBalance(room);
            }

            AssignDraftSlots(room, playerClients);

            if (!DraftTurnService.ActiveSlots(room).Any())
            {
                throw new InvalidOperationException("No active player slots are available for the draft.");
            }

            var warnings = new List<string>();
            var heroPool = draftPoolGenerator.GenerateHeroPool(room.DeadlockData, room.Bans, room.Config, room.Config.HeroPoolSize);
            if (heroPool.Count < room.Config.HeroPoolSize)
            {
                throw new InvalidOperationException($"Not enough non-banned heroes to create a {room.Config.HeroPoolSize}-hero draft pool.");
            }

            room.DraftHeroPoolKeys.Clear();
            room.DraftHeroPoolKeys.AddRange(heroPool.Select(hero => hero.Key));
            room.DraftAbilityPool.Clear();
            room.DraftAbilityPool.AddRange(draftPoolGenerator.GenerateAbilityPool(heroPool, room.DeadlockData, room.Bans, room.Config, warnings));
            room.DraftAbilityPoolKeys.Clear();
            foreach (var abilityKey in room.DraftAbilityPool.Select(item => item.AbilityKey))
            {
                room.DraftAbilityPoolKeys.Add(abilityKey);
            }

            ResetPicks(room);

            if (room.Config.FullRandom)
            {
                ValidateFullRandomDraft(room);
            }
            else if (DraftTurnService.EffectiveDraftMode(room.Config) == DraftMode.RandomHero)
            {
                var activeSlots = DraftTurnService.ActiveSlots(room).ToList();
                for (var i = 0; i < activeSlots.Count; i++)
                {
                    abilityAssignmentService.ApplyHeroPick(room, activeSlots[i], heroPool[i % heroPool.Count]);
                }
            }

            room.Status = DraftRoomStatus.Drafting;
            room.TurnOrder.Clear();
            if (!room.Config.FullRandom)
            {
                room.TurnOrder.AddRange(draftTurnService.BuildTurnOrder(room));
            }
            room.CurrentTurnIndex = 0;
            room.TimerPhase = DraftTimerPhase.Preparation;
            room.TimerEndsUtc = DateTime.UtcNow.AddSeconds(room.Config.PreparationSeconds);
            room.TimerWarningTurnIndex = null;
            room.ValidationMessages.Clear();
            room.ValidationMessages.AddRange(warnings);
            AddSound(room, DraftSoundScope.All, DraftStartSound);
            AddConsoleChatMessage(
                room,
                "Right-click an ability to recommend it or tell your allies that you want it. Spectators cannot see messages containing an in-game server connection IP address",
                throwOnDisabled: false,
                isQuick: true);
        }

        StartRoomTimer(room.Code);
        Notify(room.Code);
    }

    public void Pick(string code, string playerId, string pickedKey)
    {
        var room = GetRequiredRoom(code);
        lock (room)
        {
            if (room.Status != DraftRoomStatus.Drafting)
            {
                throw new InvalidOperationException(room.Status == DraftRoomStatus.Completed ? "Draft already completed." : "Draft has not started.");
            }

            if (room.TimerPhase != DraftTimerPhase.Picking)
            {
                throw new InvalidOperationException("The draft is still in preparation.");
            }

            var turn = room.CurrentTurn ?? throw new InvalidOperationException("No active turn.");
            var slot = room.Players.First(player => player.SlotNumber == turn.SlotNumber);
            EnsureCanPickForSlot(room, slot, playerId);
            var kind = ResolvePickKind(room, pickedKey);
            ValidatePick(room, slot, pickedKey, kind, turn.PickKind);

            ApplyPick(room, slot, pickedKey, kind);
            AddSound(room, DraftSoundScope.All, PickConfirmSound);
            AdvanceTurn(room);
        }

        Notify(room.Code);
    }

    public void FinalizeRuntimeResult(string code, string playerId, string resultId)
    {
        var room = GetRequiredRoom(code);
        lock (room)
        {
            EnsureHost(room, playerId);
            if (!room.IsCompleted) throw new InvalidOperationException("Complete the draft first.");
            if (room.RuntimeResultId is not null && room.RuntimeResultId != resultId)
                throw new InvalidOperationException("Runtime result is already finalized.");
            room.RuntimeResultId = resultId;
        }
        Notify(room.Code);
    }

    public void ReorderRegularAbility(string code, string playerId, int slotNumber, int fromIndex, int toIndex)
    {
        var room = GetRequiredRoom(code);
        lock (room)
        {
            if (room.Status == DraftRoomStatus.Lobby)
            {
                throw new InvalidOperationException("Abilities can only be reordered after the draft starts.");
            }

            if (room.RuntimeResultId is not null)
            {
                throw new InvalidOperationException("Slot order has been finalized for the Deadworks server.");
            }

            if (room.GeneratedZip is not null)
            {
                throw new InvalidOperationException("Files have already been generated for this draft.");
            }

            var slot = room.Players.FirstOrDefault(player => player.SlotNumber == slotNumber)
                       ?? throw new InvalidOperationException("Invalid player slot.");
            EnsureCanReorderForSlot(room, slot, playerId);
            var maxSlots = room.Config.FlexibleUltimateSlots ? room.Config.RequiredAbilitySlots : room.Config.RegularAbilityPicksPerPlayer;
            ValidateRegularAbilityMove(slot, fromIndex, toIndex, maxSlots);

            var abilities = slot.Loadout.RegularAbilities;
            EnsureRegularSlotCapacity(abilities, maxSlots);
            (abilities[fromIndex], abilities[toIndex]) = (abilities[toIndex], abilities[fromIndex]);
        }

        Notify(room.Code);
    }

    public bool CanPlayerPickKey(DraftRoom room, string? playerId, string key)
    {
        if (string.IsNullOrWhiteSpace(playerId) || room.CurrentTurn is null || room.Status != DraftRoomStatus.Drafting || room.TimerPhase != DraftTimerPhase.Picking)
        {
            return false;
        }

        try
        {
            var slot = room.Players.First(player => player.SlotNumber == room.CurrentTurn.SlotNumber);
            if (!CanPickForSlot(room, slot, playerId))
            {
                return false;
            }

            var kind = ResolvePickKind(room, key);
            ValidatePick(room, slot, key, kind, room.CurrentTurn.PickKind);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool CanPlayerReorderSlot(DraftRoom room, string? playerId, DraftPlayerSlot slot)
    {
        if (string.IsNullOrWhiteSpace(playerId) || room.Status == DraftRoomStatus.Lobby || room.GeneratedZip is not null || room.RuntimeResultId is not null)
        {
            return false;
        }

        return CountRegularAbilities(slot.Loadout.RegularAbilities) > 0 && CanReorderForSlot(room, slot, playerId);
    }

    public void GenerateZip(string code, string playerId)
    {
        var room = GetRequiredRoom(code);
        lock (room)
        {
            EnsureHost(room, playerId);
            if (room.Status != DraftRoomStatus.Completed)
            {
                throw new InvalidOperationException("Finish the draft before generating files.");
            }

            var validation = abilityAssignmentService.ValidateFinalDraft(room);
            var blocking = validation.Where(message => message.StartsWith("Player", StringComparison.Ordinal) ||
                                                       message.StartsWith("Duplicate", StringComparison.Ordinal)).ToList();
            if (blocking.Count > 0)
            {
                throw new InvalidOperationException(blocking[0]);
            }

            var files = modFileGenerator.Generate(room);
            deadPackerService.WriteGeneratedRoomFiles(room.Code, files);
            room.GeneratedZip = zipExportService.CreateZip(files);
            room.GeneratedZipName = $"deadlock-ability-draft-{room.Code}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.zip";
            deadPackerService.WriteGeneratedRoomArchive(room.Code, room.GeneratedZipName, room.GeneratedZip);
            room.GeneratedVpk = null;
            room.GeneratedVpkName = null;
            room.PackingError = null;

            var packingResult = deadPackerService.TryCreateVpk(room.Code, files);
            room.PackingLogPath = packingResult.LogPath;
            if (packingResult.Success && packingResult.VpkBytes is not null && packingResult.VpkPath is not null)
            {
                room.GeneratedVpk = packingResult.VpkBytes;
                room.GeneratedVpkName = Path.GetFileName(packingResult.VpkPath);
            }
            else if (!string.IsNullOrWhiteSpace(packingResult.Error))
            {
                room.PackingError = packingResult.Error;
                room.ValidationMessages.Add($"VPK generation failed: {packingResult.Error}");
            }
        }

        Notify(room.Code);
    }

    public bool CanPlayerPickCurrentTurn(DraftRoom room, string? playerId)
    {
        if (string.IsNullOrWhiteSpace(playerId) || room.CurrentTurn is null || room.TimerPhase != DraftTimerPhase.Picking)
        {
            return false;
        }

        var slot = room.Players.FirstOrDefault(player => player.SlotNumber == room.CurrentTurn.SlotNumber);
        return slot is not null && CanPickForSlot(room, slot, playerId);
    }

    private void ValidatePick(DraftRoom room, DraftPlayerSlot slot, string pickedKey, DraftPickKind actualKind, DraftPickKind requiredKind)
    {
        if (requiredKind == DraftPickKind.AnyAbility && actualKind is not (DraftPickKind.RegularAbility or DraftPickKind.UltimateAbility))
        {
            throw new InvalidOperationException("This turn requires an ability.");
        }

        if (requiredKind is not (DraftPickKind.Any or DraftPickKind.AnyAbility) && actualKind != requiredKind)
        {
            throw new InvalidOperationException(requiredKind switch
            {
                DraftPickKind.Hero => "This turn requires a hero.",
                DraftPickKind.UltimateAbility => "This turn requires an ultimate ability.",
                DraftPickKind.RegularAbility => "This turn requires a regular ability.",
                DraftPickKind.AnyAbility => "This turn requires an ability.",
                _ => "That pick is not valid for this turn."
            });
        }

        if (room.Config.DraftMode == DraftMode.Custom)
        {
            ValidateForcedBuildPick(room, slot, actualKind, requiredKind);
        }

        if (actualKind == DraftPickKind.Hero)
        {
            if (!room.DraftHeroPoolKeys.Contains(pickedKey))
            {
                throw new InvalidOperationException("Hero is not in this room's draft pool.");
            }

            if (room.PickedHeroKeys.Contains(pickedKey))
            {
                throw new InvalidOperationException("Hero has already been picked.");
            }

            if (DraftPoolGenerator.IsHeroBanned(pickedKey, room.Bans, room.Config.CustomBans))
            {
                throw new InvalidOperationException("Hero is banned.");
            }

            if (!string.IsNullOrWhiteSpace(slot.HeroKey))
            {
                throw new InvalidOperationException("This slot already has a hero.");
            }

            return;
        }

        if (!room.DraftAbilityPoolKeys.Contains(pickedKey))
        {
            throw new InvalidOperationException("Ability is not in this room's draft pool.");
        }

        if (!room.Config.AllowDuplicateAbilities && room.PickedAbilityKeys.Contains(pickedKey))
        {
            throw new InvalidOperationException("Ability has already been picked.");
        }

        if (room.InGameManaged && (slot.Loadout.RegularAbilities.Contains(pickedKey) || slot.Loadout.Ultimate == pickedKey))
            throw new InvalidOperationException("In-game matches allow the same ability on different players, but each player's four abilities must be distinct.");

        var ability = room.DeadlockData.Abilities.FirstOrDefault(item => item.Key == pickedKey)
                      ?? throw new InvalidOperationException("Ability was not found in abilities.vdata.");
        if (DraftPoolGenerator.IsAbilityBanned(ability, room.Bans, room.Config.CustomBans, room.DeadlockData))
        {
            throw new InvalidOperationException("Ability is banned.");
        }

        if (room.Config.FlexibleUltimateSlots)
        {
            if (CountRegularAbilities(slot.Loadout.RegularAbilities) >= room.Config.RequiredAbilitySlots)
            {
                throw new InvalidOperationException("This slot already has all ability slots filled.");
            }

            return;
        }

        if (actualKind == DraftPickKind.RegularAbility && CountRegularAbilities(slot.Loadout.RegularAbilities) >= room.Config.RegularAbilityPicksPerPlayer)
        {
            throw new InvalidOperationException("This slot already has all regular abilities.");
        }

        if (actualKind == DraftPickKind.UltimateAbility && !string.IsNullOrWhiteSpace(slot.Loadout.Ultimate))
        {
            throw new InvalidOperationException("This slot already has an ultimate.");
        }
    }

    private static void ValidateForcedBuildPick(DraftRoom room, DraftPlayerSlot slot, DraftPickKind actualKind, DraftPickKind requiredKind)
    {
        if (requiredKind is not (DraftPickKind.Any or DraftPickKind.AnyAbility))
        {
            return;
        }

        var remainingTurns = room.TurnOrder
            .Skip(room.CurrentTurnIndex)
            .Count(turn => turn.SlotNumber == slot.SlotNumber);
        var heroNeeded = string.IsNullOrWhiteSpace(slot.HeroKey) ? 1 : 0;
        var regularNeeded = Math.Max(0, room.Config.RegularAbilityPicksPerPlayer - CountRegularAbilities(slot.Loadout.RegularAbilities));
        var ultimateNeeded = room.Config.FlexibleUltimateSlots
            ? 0
            : Math.Max(0, room.Config.UltimatePicksPerPlayer - (string.IsNullOrWhiteSpace(slot.Loadout.Ultimate) ? 0 : 1));
        var flexibleUltimateNeeded = room.Config.FlexibleUltimateSlots
            ? Math.Max(0, room.Config.UltimatePicksPerPlayer - slot.Loadout.RegularAbilities
                .Where(key => !string.IsNullOrWhiteSpace(key))
                .Select(key => room.DeadlockData.Abilities.FirstOrDefault(ability => ability.Key == key))
                .Count(ability => ability?.PickKind == DraftPickKind.UltimateAbility))
            : 0;
        var flexibleAbilityNeeded = room.Config.FlexibleUltimateSlots
            ? Math.Max(0, room.Config.RequiredAbilitySlots - CountRegularAbilities(slot.Loadout.RegularAbilities))
            : 0;

        if (requiredKind == DraftPickKind.AnyAbility)
        {
            heroNeeded = 0;
        }

        if (heroNeeded > 0 && remainingTurns <= heroNeeded && actualKind != DraftPickKind.Hero)
        {
            throw new InvalidOperationException("You must pick a hero now to complete your build.");
        }

        if (room.Config.FlexibleUltimateSlots)
        {
            if (flexibleUltimateNeeded > 0 && remainingTurns <= flexibleUltimateNeeded && actualKind != DraftPickKind.UltimateAbility)
            {
                throw new InvalidOperationException("You must pick an ultimate now to complete your build.");
            }

            if (flexibleAbilityNeeded > 0 && remainingTurns <= flexibleAbilityNeeded && actualKind is not (DraftPickKind.RegularAbility or DraftPickKind.UltimateAbility))
            {
                throw new InvalidOperationException("You must pick an ability now to complete your build.");
            }

            return;
        }

        if (regularNeeded > 0 && remainingTurns <= regularNeeded && actualKind != DraftPickKind.RegularAbility)
        {
            throw new InvalidOperationException("You must pick a regular ability now to complete your build.");
        }

        if (ultimateNeeded > 0 && remainingTurns <= ultimateNeeded && actualKind != DraftPickKind.UltimateAbility)
        {
            throw new InvalidOperationException("You must pick an ultimate now to complete your build.");
        }
    }

    private DraftPickKind ResolvePickKind(DraftRoom room, string pickedKey)
    {
        if (room.DraftHeroPoolKeys.Contains(pickedKey))
        {
            return DraftPickKind.Hero;
        }

        var ability = room.DeadlockData.Abilities.FirstOrDefault(item => item.Key == pickedKey);
        if (ability is null || !room.DraftAbilityPoolKeys.Contains(pickedKey))
        {
            throw new InvalidOperationException("Pick is not in the current draft pool.");
        }

        return ability.PickKind;
    }

    private void ApplyPick(DraftRoom room, DraftPlayerSlot slot, string pickedKey, DraftPickKind kind)
    {
        if (kind == DraftPickKind.Hero)
        {
            var hero = room.DeadlockData.Heroes.First(item => item.Key == pickedKey);
            abilityAssignmentService.ApplyHeroPick(room, slot, hero);
        }
        else
        {
            var ability = room.DeadlockData.Abilities.First(item => item.Key == pickedKey);
            abilityAssignmentService.ApplyAbilityPick(room, slot, ability);
        }

        room.PickHistory.Add(new DraftPickRecord(slot.SlotNumber, kind, pickedKey, DateTime.UtcNow));
    }

    private void AdvanceTurn(DraftRoom room)
    {
        room.CurrentTurnIndex++;
        if (room.CurrentTurnIndex < room.TurnOrder.Count)
        {
            BeginPickTimer(room, playTurnSound: true);
            return;
        }

        room.Status = DraftRoomStatus.Completed;
        room.TimerPhase = DraftTimerPhase.None;
        room.TimerEndsUtc = DateTime.UtcNow;
        room.CompletedUtc = room.TimerEndsUtc;
        AbilityDraftShuffle.Apply(room);
        abilityAssignmentService.ValidateFinalDraft(room);
        RecordCompletedDraftStats(room);
        StopRoomTimer(room.Code);
    }

    private void StartRoomTimer(string code)
    {
        _roomTimers.AddOrUpdate(
            code,
            key => new Timer(_ => TickRoomTimer(key), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)),
            (key, existing) =>
            {
                existing.Change(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
                return existing;
            });
    }

    private void StopRoomTimer(string code)
    {
        if (_roomTimers.TryRemove(code, out var timer))
        {
            timer.Dispose();
        }
    }

    private void TickRoomTimer(string code)
    {
        var shouldNotify = false;
        var room = GetRoom(code);
        if (room is null)
        {
            StopRoomTimer(code);
            return;
        }

        lock (room)
        {
            if (room.Status != DraftRoomStatus.Drafting)
            {
                StopRoomTimer(code);
                return;
            }

            var now = DateTime.UtcNow;
            if (room.TimerPhase == DraftTimerPhase.Preparation && now >= room.TimerEndsUtc)
            {
                if (room.Config.FullRandom)
                {
                    CompleteFullRandomDraft(room);
                }
                else
                {
                    BeginPickTimer(room, playTurnSound: true);
                }
                shouldNotify = true;
            }
            else if (room.TimerPhase == DraftTimerPhase.Picking && now >= room.TimerEndsUtc)
            {
                AutoPick(room, announceRandomPick: true);
                shouldNotify = true;
            }
            else if (room.TimerPhase == DraftTimerPhase.Picking &&
                     room.TimerWarningTurnIndex != room.CurrentTurnIndex &&
                     room.TimerEndsUtc > now &&
                     (room.TimerEndsUtc - now).TotalSeconds <= 5)
            {
                room.TimerWarningTurnIndex = room.CurrentTurnIndex;
                AddSound(room, DraftSoundScope.CurrentPlayer, TimerWarningSound, CurrentTurnPlayerId(room));
                shouldNotify = true;
            }
            else
            {
                shouldNotify = true;
            }
        }

        if (shouldNotify)
        {
            Notify(code);
        }
    }

    private void BeginPickTimer(DraftRoom room, bool playTurnSound)
    {
        room.TimerPhase = DraftTimerPhase.Picking;
        room.TimerEndsUtc = DateTime.UtcNow.AddSeconds(room.Config.PickSeconds);
        room.TimerWarningTurnIndex = null;
        if (CurrentTurnIsDisconnected(room) && room.Config.AutoPickBehavior != DraftAutoPickBehavior.SkipPick)
        {
            AutoPick(room);
            return;
        }

        if (playTurnSound)
        {
            var currentPlayerId = CurrentTurnPlayerId(room);
            if (!string.IsNullOrWhiteSpace(currentPlayerId))
            {
                AddSound(room, DraftSoundScope.CurrentPlayer, TurnStartSound, currentPlayerId);
            }
        }
    }

    private void CompleteFullRandomDraft(DraftRoom room)
    {
        AssignFullRandomBuilds(room);
        room.Status = DraftRoomStatus.Completed;
        room.TimerPhase = DraftTimerPhase.None;
        room.TimerEndsUtc = DateTime.UtcNow;
        room.CompletedUtc = room.TimerEndsUtc;
        room.TimerWarningTurnIndex = null;
        AbilityDraftShuffle.Apply(room);
        abilityAssignmentService.ValidateFinalDraft(room);
        AddSound(room, DraftSoundScope.All, AutoPickSound);
        RecordCompletedDraftStats(room);
        StopRoomTimer(room.Code);
    }

    private void ValidateFullRandomDraft(DraftRoom room)
    {
        var activePlayerCount = DraftTurnService.ActiveSlots(room).Count();
        if (activePlayerCount <= 0)
        {
            throw new InvalidOperationException("Full Random requires at least one active player.");
        }

        if (room.DraftHeroPoolKeys.Count == 0)
        {
            throw new InvalidOperationException("Full Random needs at least one valid hero in the draft pool.");
        }

        if (room.DraftHeroPoolKeys.Count < activePlayerCount)
        {
            throw new InvalidOperationException($"Full Random needs at least {activePlayerCount} unique heroes.");
        }

        var poolAbilities = DraftPoolAbilities(room).ToList();
        if (room.Config.FlexibleUltimateSlots)
        {
            var needed = RequiredPoolCount(activePlayerCount, room.Config.RequiredAbilitySlots, room.Config.AllowDuplicateAbilities);
            if (poolAbilities.Count < needed)
            {
                throw new InvalidOperationException($"Full Random needs at least {needed} valid abilities for flexible slots.");
            }

            return;
        }

        var regularAbilities = poolAbilities.Count(ability => ability.PickKind == DraftPickKind.RegularAbility);
        var ultimateAbilities = poolAbilities.Count(ability => ability.PickKind == DraftPickKind.UltimateAbility);
        var neededRegular = RequiredPoolCount(activePlayerCount, room.Config.RegularAbilityPicksPerPlayer, room.Config.AllowDuplicateAbilities);
        var neededUltimate = RequiredPoolCount(activePlayerCount, room.Config.UltimatePicksPerPlayer, room.Config.AllowDuplicateAbilities);
        if (regularAbilities < neededRegular)
        {
            throw new InvalidOperationException($"Full Random needs at least {neededRegular} valid regular abilities.");
        }

        if (ultimateAbilities < neededUltimate)
        {
            throw new InvalidOperationException($"Full Random needs at least {neededUltimate} valid ultimate abilities.");
        }
    }

    private void AssignFullRandomBuilds(DraftRoom room)
    {
        var heroKeys = room.DraftHeroPoolKeys.ToList();
        var regularAbilityKeys = DraftPoolAbilities(room)
            .Where(ability => ability.PickKind == DraftPickKind.RegularAbility)
            .Select(ability => ability.Key)
            .ToList();
        var ultimateAbilityKeys = DraftPoolAbilities(room)
            .Where(ability => ability.PickKind == DraftPickKind.UltimateAbility)
            .Select(ability => ability.Key)
            .ToList();
        var anyAbilityKeys = regularAbilityKeys.Concat(ultimateAbilityKeys).ToList();

        foreach (var slot in DraftTurnService.ActiveSlots(room).OrderBy(_ => RandomNumberGenerator.GetInt32(int.MaxValue)))
        {
            var heroKey = SelectRandomKey(heroKeys, room.PickedHeroKeys, new HashSet<string>(StringComparer.Ordinal), allowGlobalDuplicates: false, "hero");
            var hero = room.DeadlockData.Heroes.First(item => item.Key == heroKey);
            abilityAssignmentService.ApplyHeroPick(room, slot, hero);
            room.PickHistory.Add(new DraftPickRecord(slot.SlotNumber, DraftPickKind.Hero, heroKey, DateTime.UtcNow));

            var localAbilities = new HashSet<string>(StringComparer.Ordinal);
            if (room.Config.FlexibleUltimateSlots)
            {
                for (var i = 0; i < room.Config.RequiredAbilitySlots; i++)
                {
                    AssignRandomAbility(room, slot, anyAbilityKeys, localAbilities);
                }
            }
            else
            {
                for (var i = 0; i < room.Config.RegularAbilityPicksPerPlayer; i++)
                {
                    AssignRandomAbility(room, slot, regularAbilityKeys, localAbilities);
                }

                for (var i = 0; i < room.Config.UltimatePicksPerPlayer; i++)
                {
                    AssignRandomAbility(room, slot, ultimateAbilityKeys, localAbilities);
                }
            }
        }
    }

    private void AssignRandomAbility(DraftRoom room, DraftPlayerSlot slot, IReadOnlyList<string> pool, HashSet<string> localAbilities)
    {
        var abilityKey = SelectRandomKey(pool, room.PickedAbilityKeys, localAbilities, room.Config.AllowDuplicateAbilities, "ability");
        var ability = room.DeadlockData.Abilities.First(item => item.Key == abilityKey);
        abilityAssignmentService.ApplyAbilityPick(room, slot, ability);
        localAbilities.Add(abilityKey);
        room.PickHistory.Add(new DraftPickRecord(slot.SlotNumber, ability.PickKind, abilityKey, DateTime.UtcNow));
    }

    private static string SelectRandomKey(
        IReadOnlyCollection<string> pool,
        ISet<string> globalUsed,
        ISet<string> localUsed,
        bool allowGlobalDuplicates,
        string itemType)
    {
        var candidates = pool
            .Where(key => (allowGlobalDuplicates || !globalUsed.Contains(key)) && !localUsed.Contains(key))
            .OrderBy(_ => RandomNumberGenerator.GetInt32(int.MaxValue))
            .ToList();
        if (candidates.Count == 0)
        {
            throw new InvalidOperationException($"Full Random could not find a valid {itemType} candidate.");
        }

        return candidates[0];
    }

    private IEnumerable<AbilityDefinition> DraftPoolAbilities(DraftRoom room) =>
        room.DraftAbilityPoolKeys
            .Select(key => room.DeadlockData.Abilities.FirstOrDefault(ability => ability.Key == key))
            .Where(ability => ability is not null)
            .Cast<AbilityDefinition>();

    private static int RequiredPoolCount(int activePlayerCount, int picksPerPlayer, bool allowDuplicates) =>
        picksPerPlayer <= 0 ? 0 : allowDuplicates ? picksPerPlayer : activePlayerCount * picksPerPlayer;

    private void AutoPick(DraftRoom room, bool announceRandomPick = false)
    {
        var turn = room.CurrentTurn;
        if (turn is null)
        {
            room.Status = DraftRoomStatus.Completed;
            room.TimerPhase = DraftTimerPhase.None;
            room.CompletedUtc = DateTime.UtcNow;
            RecordCompletedDraftStats(room);
            StopRoomTimer(room.Code);
            return;
        }

        var slot = room.Players.First(player => player.SlotNumber == turn.SlotNumber);
        if (room.Config.AutoPickBehavior == DraftAutoPickBehavior.SkipPick && !slot.IsBot && !turn.IsRetry)
        {
            room.ValidationMessages.Add($"{slot.NameOrFallback} skipped a pick; their turn moves to the end.");
            room.TurnOrder.Add(turn with { IsRetry = true });
            AdvanceTurn(room);
            return;
        }

        var candidate = FindRandomValidPick(room, slot, turn.PickKind);
        if (candidate is null)
        {
            room.ValidationMessages.Add($"No valid auto-pick candidate for {slot.NameOrFallback}; skipped this turn.");
            AdvanceTurn(room);
            return;
        }

        var kind = ResolvePickKind(room, candidate);
        ApplyPick(room, slot, candidate, kind);
        if (announceRandomPick)
        {
            AddRandomPickChatMessage(room, slot, candidate);
        }

        AddSound(room, DraftSoundScope.All, AutoPickSound);
        AdvanceTurn(room);
    }

    private string? FindRandomValidPick(DraftRoom room, DraftPlayerSlot slot, DraftPickKind requiredKind)
    {
        var candidates = new List<string>();
        if (requiredKind is DraftPickKind.Any or DraftPickKind.Hero)
        {
            candidates.AddRange(room.DraftHeroPoolKeys);
        }

        if (requiredKind is DraftPickKind.Any or DraftPickKind.AnyAbility or DraftPickKind.RegularAbility or DraftPickKind.UltimateAbility)
        {
            candidates.AddRange(room.DraftAbilityPoolKeys);
        }

        var validCandidates = candidates
            .Where(key =>
            {
                try
                {
                    var kind = ResolvePickKind(room, key);
                    ValidatePick(room, slot, key, kind, requiredKind);
                    return true;
                }
                catch
                {
                    return false;
                }
            })
            .ToList();

        if (room.Config.AutoPickBehavior == DraftAutoPickBehavior.SameSourceHeroIfPossible &&
            !string.IsNullOrWhiteSpace(slot.HeroKey))
        {
            var sameSourcePick = validCandidates
                .Select(key => room.DeadlockData.Abilities.FirstOrDefault(ability => ability.Key == key))
                .Where(ability => ability?.SourceHeroKey == slot.HeroKey)
                .OrderBy(_ => RandomNumberGenerator.GetInt32(int.MaxValue))
                .FirstOrDefault();
            if (sameSourcePick is not null)
            {
                return sameSourcePick.Key;
            }
        }

        return validCandidates.OrderBy(_ => RandomNumberGenerator.GetInt32(int.MaxValue)).FirstOrDefault();
    }

    private static string? CurrentTurnPlayerId(DraftRoom room)
    {
        var turn = room.CurrentTurn;
        return turn is null
            ? null
            : room.Players.FirstOrDefault(player => player.SlotNumber == turn.SlotNumber)?.PlayerId;
    }

    private static bool CurrentTurnIsDisconnected(DraftRoom room)
    {
        var turn = room.CurrentTurn;
        if (turn is null)
        {
            return false;
        }

        var slot = room.Players.FirstOrDefault(player => player.SlotNumber == turn.SlotNumber);
        if (slot is null || slot.IsBot)
        {
            return false;
        }

        return slot.IsDisconnected ||
               (!string.IsNullOrWhiteSpace(slot.PlayerId) &&
                !room.Clients.Any(client => client.PlayerId == slot.PlayerId && client.IsConnected));
    }

    private static void AddSound(DraftRoom room, DraftSoundScope scope, string soundPath, string? targetPlayerId = null)
    {
        var nextId = room.SoundEvents.Count == 0 ? 1 : room.SoundEvents[^1].Id + 1;
        room.SoundEvents.Add(new DraftSoundEvent(nextId, scope, soundPath, targetPlayerId, DateTime.UtcNow));
        if (room.SoundEvents.Count > 80)
        {
            room.SoundEvents.RemoveRange(0, room.SoundEvents.Count - 80);
        }
    }

    private static void ResetPicks(DraftRoom room)
    {
        room.PickedHeroKeys.Clear();
        room.PickedAbilityKeys.Clear();
        room.PickHistory.Clear();
        room.ShuffleAssignments.Clear();
        room.SoundEvents.Clear();
        room.GeneratedZip = null;
        room.GeneratedZipName = null;
        room.GeneratedVpk = null;
        room.GeneratedVpkName = null;
        room.PackingLogPath = null;
        room.PackingError = null;
        room.LastError = null;
        room.CompletedUtc = null;

        foreach (var player in room.Players)
        {
            player.HeroKey = null;
            player.Loadout.Weapon = null;
            player.Loadout.RegularAbilities.Clear();
            player.Loadout.Ultimate = null;
        }
    }

    public void MarkBansChanged()
    {
        foreach (var room in _rooms.Values)
        {
            lock (room)
            {
                if (room.Status == DraftRoomStatus.Lobby)
                {
                    continue;
                }

                room.ValidationMessages.Add("Server bans changed after this room was created. Existing draft pools keep their original ban snapshot.");
            }

            Notify(room.Code);
        }
    }

    public void RefreshDisplayData(ParsedDeadlockData data)
    {
        foreach (var room in _rooms.Values)
        {
            lock (room)
            {
                room.DeadlockData = data;
            }

            Notify(room.Code);
        }
    }

    private static void ValidateRoomStartConfig(DraftRoom room)
    {
        var playerClients = PlayerClients(room).ToList();
        if (playerClients.Count > room.Config.MaxPlayers)
        {
            throw new InvalidOperationException($"This room allows {room.Config.MaxPlayers} players, but {playerClients.Count} joined.");
        }

        var hiddenKingCount = playerClients.Count(client => client.Team == DeadlockTeam.HiddenKing);
        var archmotherCount = playerClients.Count(client => client.Team == DeadlockTeam.Archmother);
        if (room.Config.TeamBalance == DraftTeamBalance.RequireEqualTeams && hiddenKingCount != archmotherCount)
        {
            throw new InvalidOperationException("Custom team balance requires equal teams before starting.");
        }

        var availableHeroes = room.DeadlockData.Heroes
            .Count(hero => !DraftPoolGenerator.IsHeroBanned(hero.Key, room.Bans, room.Config.CustomBans));
        if (room.Config.HeroPoolSize > availableHeroes)
        {
            throw new InvalidOperationException($"Hero pool size cannot exceed available non-banned heroes ({availableHeroes}).");
        }

        var activePlayerCount = room.Config.AllowEmptySlotsAsBots ? room.Config.MaxPlayers : playerClients.Count;
        if (room.Config.HeroPoolSize < activePlayerCount)
        {
            throw new InvalidOperationException("Hero pool size must be at least active player count.");
        }
    }

    private static void ApplyTeamBalance(DraftRoom room)
    {
        if (room.Config.TeamBalance != DraftTeamBalance.AutoBalanceOnStart)
        {
            return;
        }

        var clients = PlayerClients(room).OrderBy(_ => RandomNumberGenerator.GetInt32(int.MaxValue)).ToList();
        var hiddenCapacity = TeamDraftSlotCount(room.Config, DeadlockTeam.HiddenKing);
        for (var i = 0; i < clients.Count; i++)
        {
            clients[i].Team = i < hiddenCapacity ? DeadlockTeam.HiddenKing : DeadlockTeam.Archmother;
            clients[i].IsReady = false;
        }
    }

    private static void AssignDraftSlots(DraftRoom room, IReadOnlyCollection<DraftClientSession> clients)
    {
        room.Players.Clear();

        var hiddenKing = clients.Where(client => client.Team == DeadlockTeam.HiddenKing).ToList();
        var archmother = clients.Where(client => client.Team == DeadlockTeam.Archmother).ToList();
        var hiddenTarget = room.Config.AllowEmptySlotsAsBots ? TeamDraftSlotCount(room.Config, DeadlockTeam.HiddenKing) : hiddenKing.Count;
        var archTarget = room.Config.AllowEmptySlotsAsBots ? TeamDraftSlotCount(room.Config, DeadlockTeam.Archmother) : archmother.Count;
        BalanceDraftSlotTargets(room.Config.MaxPlayers, hiddenKing.Count, archmother.Count, ref hiddenTarget, ref archTarget);

        AddTeamSlots(room, DeadlockTeam.HiddenKing, hiddenKing, hiddenTarget, firstSlotNumber: 1);
        AddTeamSlots(room, DeadlockTeam.Archmother, archmother, archTarget, firstSlotNumber: hiddenTarget + 1);
    }

    private static void AddTeamSlots(DraftRoom room, DeadlockTeam team, List<DraftClientSession> clients, int targetCount, int firstSlotNumber)
    {
        var shuffled = room.Config.DraftMode == DraftMode.Custom && room.Config.PickOrder == DraftPickOrder.FixedLobbyOrder
            ? clients.ToList()
            : clients.OrderBy(_ => RandomNumberGenerator.GetInt32(int.MaxValue)).ToList();

        for (var i = 0; i < targetCount; i++)
        {
            var slot = new DraftPlayerSlot
            {
                SlotNumber = firstSlotNumber + i,
                TeamSlotIndex = i + 1,
                Team = team,
                IsReady = i >= shuffled.Count
            };

            if (i < shuffled.Count)
            {
                var client = shuffled[i];
                client.SlotNumber = slot.SlotNumber;
                client.LastSeenUtc = DateTime.UtcNow;
                slot.PlayerId = client.PlayerId;
                slot.DisplayName = client.DisplayName;
                slot.IsHost = client.IsHost;
                slot.IsReady = client.IsReady;
                slot.IsDisconnected = !client.IsConnected;
                slot.LastSeenUtc = DateTime.UtcNow;
            }
            else
            {
                slot.IsBot = true;
                slot.DisplayName = $"{slot.TeamName()} Bot {slot.TeamIndex()}";
            }

            room.Players.Add(slot);
        }
    }

    private static void BalanceDraftSlotTargets(int maxPlayers, int hiddenPlayers, int archPlayers, ref int hiddenTarget, ref int archTarget)
    {
        hiddenTarget = Math.Max(hiddenTarget, hiddenPlayers);
        archTarget = Math.Max(archTarget, archPlayers);
        var max = Math.Max(1, maxPlayers <= 0 ? 12 : maxPlayers);
        while (hiddenTarget + archTarget > max)
        {
            if (hiddenTarget > hiddenPlayers && hiddenTarget >= archTarget)
            {
                hiddenTarget--;
            }
            else if (archTarget > archPlayers)
            {
                archTarget--;
            }
            else
            {
                break;
            }
        }
    }

    private JoinRoomResult AddClient(DraftRoom room, string playerName, DeadlockTeam team, bool isHost)
    {
        if (string.IsNullOrWhiteSpace(playerName))
        {
            throw new InvalidOperationException("Enter your name before joining.");
        }

        if (team == DeadlockTeam.Console || (isHost && team == DeadlockTeam.Spectator))
        {
            throw new InvalidOperationException("Invalid team.");
        }

        var normalizedName = playerName.Trim();
        if (team == DeadlockTeam.Spectator)
        {
            var oldSpectator = room.Clients.FirstOrDefault(client =>
                client.Team == DeadlockTeam.Spectator &&
                !client.IsConnected &&
                string.Equals(client.DisplayName, normalizedName, StringComparison.Ordinal));
            if (oldSpectator is not null)
            {
                room.Clients.Remove(oldSpectator);
            }

            var spectator = new DraftClientSession
            {
                PlayerId = Guid.NewGuid().ToString("N"),
                DisplayName = normalizedName,
                IsHost = false,
                Team = DeadlockTeam.Spectator,
                IsReady = true,
                LastSeenUtc = DateTime.UtcNow
            };
            room.Clients.Add(spectator);
            return new JoinRoomResult(room.Code, spectator.PlayerId, null);
        }

        if (PlayerClients(room).Count() >= Math.Max(1, room.Config.MaxPlayers <= 0 ? 12 : room.Config.MaxPlayers))
        {
            throw new InvalidOperationException($"This room already has the max player count ({room.Config.MaxPlayers}).");
        }

        var capacity = TeamCapacity(room.Config, team);
        if (room.Clients.Count(client => client.Team == team) >= capacity)
        {
            throw new InvalidOperationException($"{TeamName(team)} already has {capacity} players.");
        }

        var client = new DraftClientSession
        {
            PlayerId = Guid.NewGuid().ToString("N"),
            DisplayName = normalizedName,
            IsHost = isHost,
            Team = team,
            IsReady = false,
            LastSeenUtc = DateTime.UtcNow
        };
        room.Clients.Add(client);
        return new JoinRoomResult(room.Code, client.PlayerId, null);
    }

    private JoinRoomResult ReconnectStartedDraft(DraftRoom room, string playerName)
    {
        if (room.Status != DraftRoomStatus.Drafting)
        {
            throw new InvalidOperationException("This draft is no longer accepting players.");
        }

        var normalizedName = playerName.Trim();
        if (string.IsNullOrWhiteSpace(normalizedName))
        {
            throw new InvalidOperationException("Enter your name before joining.");
        }

        var matches = room.Players
            .Where(slot => slot.IsDisconnected &&
                           !room.Clients.Any(client => client.PlayerId == slot.PlayerId && client.SteamId64 is not null) &&
                           !slot.IsBot &&
                           !slot.IsHost &&
                           string.Equals(slot.DisplayName, normalizedName, StringComparison.Ordinal))
            .ToList();
        if (matches.Count == 0)
        {
            throw new InvalidOperationException("Draft already started. You can only reconnect using the same nickname as a disconnected player.");
        }

        if (matches.Count > 1)
        {
            throw new InvalidOperationException("Multiple disconnected players use that nickname. Reconnect is ambiguous.");
        }

        var slot = matches[0];
        var previousClient = room.Clients.FirstOrDefault(client => client.PlayerId == slot.PlayerId && !client.IsConnected);
        if (previousClient is null)
        {
            throw new InvalidOperationException("Draft already started. You can only reconnect using the same nickname as a disconnected player.");
        }

        room.Clients.Remove(previousClient);
        var client = new DraftClientSession
        {
            PlayerId = Guid.NewGuid().ToString("N"),
            DisplayName = slot.DisplayName,
            IsHost = false,
            Team = slot.Team,
            IsReady = slot.IsReady,
            IsConnected = true,
            SlotNumber = slot.SlotNumber,
            LastSeenUtc = DateTime.UtcNow
        };
        room.Clients.Add(client);

        slot.PlayerId = client.PlayerId;
        slot.IsDisconnected = false;
        slot.LastSeenUtc = client.LastSeenUtc;
        return new JoinRoomResult(room.Code, client.PlayerId, slot.SlotNumber);
    }

    private void RemoveClientFromRoom(DraftRoom room, DraftClientSession client, string? notice, bool wasKicked)
    {
        if (!string.IsNullOrWhiteSpace(notice))
        {
            _playerNotices[$"{room.Code}:{client.PlayerId}"] = notice;
        }

        room.Clients.Remove(client);
        if (client.SlotNumber is not null)
        {
            var slot = room.Players.FirstOrDefault(item => item.SlotNumber == client.SlotNumber);
            if (slot is not null)
            {
                if (room.Status == DraftRoomStatus.Lobby)
                {
                    slot.PlayerId = null;
                    slot.DisplayName = string.Empty;
                    slot.IsHost = false;
                    slot.IsReady = false;
                    slot.LastSeenUtc = null;
                    slot.IsDisconnected = false;
                }
                else
                {
                    slot.IsDisconnected = true;
                    slot.LastSeenUtc = null;
                }
            }
        }

        client.IsConnected = false;
        client.SlotNumber = null;
        if (wasKicked &&
            room.Status == DraftRoomStatus.Drafting &&
            room.TimerPhase == DraftTimerPhase.Picking &&
            CurrentTurnIsDisconnected(room))
        {
            AutoPick(room);
        }
    }

    private static string TeamName(DeadlockTeam team) => team switch
    {
        DeadlockTeam.HiddenKing => "The Hidden King",
        DeadlockTeam.Archmother => "The Archmother",
        DeadlockTeam.Spectator => "Spectators",
        DeadlockTeam.Console => "Console",
        _ => "Unknown"
    };

    private static bool IsPlayerTeam(DeadlockTeam team) =>
        team is DeadlockTeam.HiddenKing or DeadlockTeam.Archmother;

    private static IEnumerable<DraftClientSession> PlayerClients(DraftRoom room) =>
        room.Clients.Where(client => IsPlayerTeam(client.Team));

    private static IEnumerable<DraftClientSession> SpectatorClients(DraftRoom room) =>
        room.Clients.Where(client => client.Team == DeadlockTeam.Spectator);

    private static DraftClientSession GetClient(DraftRoom room, string playerId) =>
        room.Clients.FirstOrDefault(client => client.PlayerId == playerId)
        ?? throw new InvalidOperationException("Invalid player session.");

    private DraftRoom GetRequiredRoom(string code) =>
        GetRoom(code) ?? throw new InvalidOperationException("Invalid room code.");

    private static void EnsureHost(DraftRoom room, string playerId)
    {
        if (!room.Clients.Any(player => player.PlayerId == playerId && player.IsHost && player.Team != DeadlockTeam.Spectator))
        {
            throw new InvalidOperationException("Only the room host can do that.");
        }
    }

    private static void EnsureCanPickForSlot(DraftRoom room, DraftPlayerSlot slot, string playerId)
    {
        if (!CanPickForSlot(room, slot, playerId))
        {
            throw new InvalidOperationException("It is not your turn.");
        }
    }

    private static void EnsureCanReorderForSlot(DraftRoom room, DraftPlayerSlot slot, string playerId)
    {
        if (!CanReorderForSlot(room, slot, playerId))
        {
            throw new InvalidOperationException("You can only reorder your own ability slots.");
        }
    }

    private static bool CanPickForSlot(DraftRoom room, DraftPlayerSlot slot, string playerId)
    {
        var client = room.Clients.FirstOrDefault(player => player.PlayerId == playerId);
        if (client is null || !client.IsConnected)
        {
            return false;
        }

        if (client.Team == DeadlockTeam.Spectator)
        {
            return false;
        }

        if (slot.PlayerId == playerId && !slot.IsDisconnected)
        {
            return true;
        }

        if (client.IsHost && slot.IsBot)
        {
            return true;
        }

        return client.IsHost && room.Config.AllowHostOverridePicks;
    }

    private static bool CanReorderForSlot(DraftRoom room, DraftPlayerSlot slot, string playerId) =>
        CanPickForSlot(room, slot, playerId);

    private static void ValidateRegularAbilityMove(DraftPlayerSlot slot, int fromIndex, int toIndex, int maxRegularSlots)
    {
        var abilities = slot.Loadout.RegularAbilities;
        if (fromIndex < 0 || toIndex < 0 || fromIndex >= maxRegularSlots || toIndex >= maxRegularSlots)
        {
            throw new InvalidOperationException("Invalid ability slot reorder request.");
        }

        EnsureRegularSlotCapacity(abilities, maxRegularSlots);
        if (string.IsNullOrWhiteSpace(abilities[fromIndex]))
        {
            throw new InvalidOperationException("Only occupied normal ability slots can be dragged.");
        }

        if (fromIndex >= maxRegularSlots || toIndex >= maxRegularSlots)
        {
            throw new InvalidOperationException("Only normal ability slots 1 to 3 can be reordered.");
        }
    }

    private static int CountRegularAbilities(IEnumerable<string> abilities) =>
        abilities.Count(ability => !string.IsNullOrWhiteSpace(ability));

    private static void EnsureRegularSlotCapacity(List<string> abilities, int maxRegularSlots)
    {
        while (abilities.Count < maxRegularSlots)
        {
            abilities.Add(string.Empty);
        }

        if (abilities.Count > maxRegularSlots)
        {
            abilities.RemoveRange(maxRegularSlots, abilities.Count - maxRegularSlots);
        }
    }

    private static void AddChatMessage(DraftRoom room, DraftClientSession client, DraftChatScope scope, string message, bool isQuick)
    {
        if (room.Config.DisableChat)
        {
            throw new InvalidOperationException("Chat is disabled for this room.");
        }

        if (!client.IsConnected)
        {
            throw new InvalidOperationException("Reconnect before sending chat messages.");
        }

        if (client.Team == DeadlockTeam.Spectator)
        {
            scope = DraftChatScope.Spectators;
        }
        else if (scope == DraftChatScope.Spectators)
        {
            throw new InvalidOperationException("Only spectators can send spectator chat.");
        }

        var clean = CleanChatMessage(message);
        if (string.IsNullOrWhiteSpace(clean))
        {
            throw new InvalidOperationException("Enter a message before sending.");
        }

        if (clean.Length > MaxChatMessageLength)
        {
            throw new InvalidOperationException($"Chat messages cannot be longer than {MaxChatMessageLength} characters.");
        }

        AddRoomChatMessage(room, client.PlayerId, client.DisplayName, client.Team, scope, clean, isQuick);
    }

    private static void AddConsoleChatMessage(DraftRoom room, string message, bool throwOnDisabled = true, bool isQuick = false)
    {
        if (room.Config.DisableChat)
        {
            if (throwOnDisabled)
            {
                throw new InvalidOperationException("Chat is disabled for this room.");
            }

            return;
        }

        var clean = CleanChatMessage(message);
        if (string.IsNullOrWhiteSpace(clean))
        {
            if (throwOnDisabled)
            {
                throw new InvalidOperationException("Enter a message before sending.");
            }

            return;
        }

        if (clean.Length > MaxChatMessageLength)
        {
            clean = clean[..MaxChatMessageLength];
        }

        AddRoomChatMessage(room, "console", "console", DeadlockTeam.Console, DraftChatScope.All, clean, isQuick);
    }

    private static void AddRandomPickChatMessage(DraftRoom room, DraftPlayerSlot slot, string pickedKey)
    {
        if (room.Config.DisableChat)
        {
            return;
        }

        var itemName = QuickChatItemName(room, pickedKey);
        var clean = CleanChatMessage($"Randomly picks {itemName}");
        if (string.IsNullOrWhiteSpace(clean))
        {
            return;
        }

        if (clean.Length > MaxChatMessageLength)
        {
            clean = clean[..MaxChatMessageLength];
        }

        AddRoomChatMessage(room, slot.PlayerId ?? string.Empty, slot.NameOrFallback, slot.Team, DraftChatScope.All, clean, isQuick: true);
    }

    private static void AddRoomChatMessage(
        DraftRoom room,
        string senderPlayerId,
        string senderName,
        DeadlockTeam senderTeam,
        DraftChatScope scope,
        string cleanMessage,
        bool isQuick)
    {
        var id = room.ChatMessages.Count == 0 ? 1 : room.ChatMessages[^1].Id + 1;
        room.ChatMessages.Add(new DraftChatMessage(
            id,
            senderPlayerId,
            senderName,
            senderTeam,
            scope,
            cleanMessage,
            DateTime.UtcNow,
            isQuick));

        if (room.ChatMessages.Count > 200)
        {
            room.ChatMessages.RemoveRange(0, room.ChatMessages.Count - 200);
        }
    }

    private static string CleanChatMessage(string message)
    {
        var trimmed = (message ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(trimmed.Length);
        foreach (var character in trimmed)
        {
            builder.Append(char.IsControl(character) ? ' ' : character);
        }

        return string.Join(' ', builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static string QuickChatItemName(DraftRoom room, string pickedKey)
    {
        var hero = room.DeadlockData.Heroes.FirstOrDefault(item => item.Key == pickedKey);
        if (hero is not null)
        {
            return hero.DisplayName;
        }

        var ability = room.DeadlockData.Abilities.FirstOrDefault(item => item.Key == pickedKey);
        if (ability is null)
        {
            throw new InvalidOperationException("That draft item was not found.");
        }

        return IsBlindRegularHidden(room, ability) ? "Hidden ability" : ability.DisplayName;
    }

    private static bool IsBlindRegularHidden(DraftRoom room, AbilityDefinition ability) =>
        room.Config.DraftMode == DraftMode.Custom &&
        room.Config.BlindDraft &&
        room.Status != DraftRoomStatus.Completed &&
        ability.PickKind == DraftPickKind.RegularAbility;

    private static string NormalizeCode(string code) => code.Trim().ToUpperInvariant();

    private void RecordCompletedDraftStats(DraftRoom room)
    {
        if (room.CompletedStatsRecorded)
        {
            return;
        }

        draftStatsService.RecordCompletedDraft(room);
        room.CompletedStatsRecorded = true;
    }

    private static string HostName(DraftRoom room) =>
        room.Clients.FirstOrDefault(client => client.IsHost)?.DisplayName
        ?? room.Players.FirstOrDefault(player => player.IsHost)?.DisplayName
        ?? "Unknown";

    private static List<DraftStatsParticipantRecord> StatsParticipants(DraftRoom room) =>
        DraftTurnService.ActiveSlots(room)
            .Where(player => !player.IsBot)
            .OrderBy(player => player.Team)
            .ThenBy(player => player.TeamIndex())
            .Select(player => new DraftStatsParticipantRecord(player.NameOrFallback, room.IsPublicQueue ? StatsTeamCode(player).TrimEnd('*') : StatsTeamCode(player)))
            .ToList();

    private static string DraftModeLabel(DraftMode mode) => mode switch
    {
        DraftMode.FreePick => "Free Pick",
        DraftMode.Classic => "Classic",
        DraftMode.RandomHero => "Random Hero",
        DraftMode.Custom => "Custom",
        _ => "Unknown"
    };

    private static string TeamCode(DeadlockTeam team) => team switch
    {
        DeadlockTeam.HiddenKing => "HK",
        DeadlockTeam.Archmother => "AM",
        DeadlockTeam.Spectator => "SPEC",
        DeadlockTeam.Console => "CONSOLE",
        _ => "Unknown"
    };

    private static string StatsTeamCode(DraftPlayerSlot player) =>
        player.IsHost ? $"{TeamCode(player.Team)}*" : TeamCode(player.Team);

    private static void ApplyRoomConfig(
        DraftRoomConfig target,
        DraftRoomConfig source,
        ParsedDeadlockData data,
        DraftTimingOptions timing,
        IReadOnlyCollection<DraftClientSession>? existingClients = null)
    {
        target.DraftMode = source.DraftMode;
        target.AllowEmptySlotsAsBots = source.AllowEmptySlotsAsBots;
        target.AllowHostOverridePicks = source.DraftMode == DraftMode.Custom && source.AllowHostOverridePicks;

        if (source.DraftMode != DraftMode.Custom)
        {
            target.CustomBaseDraftMode = DraftMode.FreePick;
            target.AllowDuplicateAbilities = false;
            target.FlexibleUltimateSlots = false;
            target.BlindDraft = false;
            target.FullRandom = false;
            target.AbilityDraftShuffle = false;
            target.MaxPlayers = 12;
            target.HeroPoolSize = 18;
            target.DisableChat = source.DisableChat;
            target.PreparationSeconds = PositiveOrDefault(timing.PreparationSeconds, 30);
            target.PickSeconds = PositiveOrDefault(timing.PickSeconds, 10);
            target.RequiredHeroCount = 1;
            target.RequiredAbilitySlots = 4;
            target.RegularAbilityPicksPerPlayer = 3;
            target.UltimatePicksPerPlayer = 1;
            target.PickOrder = DraftPickOrder.AlternatingTeamsSnake;
            target.AutoPickBehavior = DraftAutoPickBehavior.RandomValidPick;
            target.TeamBalance = DraftTeamBalance.AllowUnevenTeams;
            ReplaceBanList(target.CustomBans, new DeadlockBanList());
            return;
        }

        target.CustomBaseDraftMode = source.CustomBaseDraftMode is DraftMode.Classic or DraftMode.RandomHero
            ? source.CustomBaseDraftMode
            : DraftMode.FreePick;
        target.PreparationSeconds = PositiveOrDefault(source.PreparationSeconds, timing.PreparationSeconds, 30);
        target.PickSeconds = PositiveOrDefault(source.PickSeconds, timing.PickSeconds, 10);
        target.HeroPoolSize = Math.Clamp(source.HeroPoolSize <= 0 ? 18 : source.HeroPoolSize, 1, Math.Max(1, data.Heroes.Count));
        target.MaxPlayers = Math.Clamp(source.MaxPlayers <= 0 ? 12 : source.MaxPlayers, 1, target.HeroPoolSize);
        target.AllowDuplicateAbilities = source.AllowDuplicateAbilities;
        target.FlexibleUltimateSlots = source.FlexibleUltimateSlots;
        target.BlindDraft = source.BlindDraft;
        target.FullRandom = source.FullRandom;
        target.AbilityDraftShuffle = source.AbilityDraftShuffle;
        target.DisableChat = source.DisableChat;
        target.RequiredHeroCount = 1;
        target.RequiredAbilitySlots = 4;
        target.UltimatePicksPerPlayer = target.FlexibleUltimateSlots ? 0 : 1;
        if (!target.FlexibleUltimateSlots)
        {
            target.RequiredAbilitySlots = Math.Min(target.RequiredAbilitySlots, 3 + target.UltimatePicksPerPlayer);
        }

        target.RegularAbilityPicksPerPlayer = target.FlexibleUltimateSlots
            ? target.RequiredAbilitySlots
            : Math.Max(0, target.RequiredAbilitySlots - target.UltimatePicksPerPlayer);
        target.PickOrder = source.PickOrder;
        target.AutoPickBehavior = source.AutoPickBehavior;
        target.TeamBalance = source.TeamBalance;
        ReplaceBanList(target.CustomBans, CloneCustomBans(source.CustomBans, data));
        ValidateRoomConfig(target, data, existingClients);
    }

    private static void ValidateRoomConfig(DraftRoomConfig config, ParsedDeadlockData data, IReadOnlyCollection<DraftClientSession>? clients)
    {
        if (clients is not null)
        {
            var playerClients = clients.Where(client => IsPlayerTeam(client.Team)).ToList();
            if (playerClients.Count > config.MaxPlayers)
            {
                throw new InvalidOperationException($"Max players cannot be lower than the current lobby size ({playerClients.Count}).");
            }

            foreach (var team in PlayerTeams)
            {
                var teamCount = playerClients.Count(client => client.Team == team);
                var capacity = TeamCapacity(config, team);
                if (teamCount > capacity)
                {
                    throw new InvalidOperationException($"{TeamName(team)} already has {teamCount} players; this Custom max allows {capacity}.");
                }
            }
        }

        var availableNonBannedHeroes = data.Heroes.Count(hero => !DraftPoolGenerator.IsHeroBanned(hero.Key, new DeadlockBanList(), config.CustomBans));
        if (config.HeroPoolSize > availableNonBannedHeroes)
        {
            throw new InvalidOperationException($"Hero pool size cannot exceed available non-banned heroes ({availableNonBannedHeroes}).");
        }

        if (config.MaxPlayers > config.HeroPoolSize)
        {
            throw new InvalidOperationException("Max players cannot be higher than hero pool size.");
        }

    }

    private static DeadlockBanList CloneCustomBans(DeadlockBanList source, ParsedDeadlockData data)
    {
        var bans = new DeadlockBanList();
        ReplaceBanList(bans, source);
        bans.UnbannedAbilities.RemoveWhere(key =>
        {
            var ability = data.Abilities.FirstOrDefault(item => item.Key == key);
            return ability is null || DraftPoolGenerator.IsAbilityAutoBanned(ability, data);
        });
        return bans;
    }

    private static void ReplaceBanList(DeadlockBanList target, DeadlockBanList source)
    {
        target.BannedHeroes.Clear();
        target.UnbannedHeroes.Clear();
        target.BannedAbilities.Clear();
        target.UnbannedAbilities.Clear();
        target.BannedHeroes.UnionWith(source.BannedHeroes);
        target.UnbannedHeroes.UnionWith(source.UnbannedHeroes);
        target.BannedAbilities.UnionWith(source.BannedAbilities);
        target.UnbannedAbilities.UnionWith(source.UnbannedAbilities);
    }

    private static int TeamCapacity(DraftRoomConfig config, DeadlockTeam team)
    {
        if (team == DeadlockTeam.Spectator)
        {
            return int.MaxValue;
        }

        return TeamDraftSlotCount(config, team);
    }

    private static int TeamDraftSlotCount(DraftRoomConfig config, DeadlockTeam team)
    {
        if (!IsPlayerTeam(team))
        {
            return 0;
        }

        var maxPlayers = Math.Max(1, config.MaxPlayers <= 0 ? 12 : config.MaxPlayers);
        var hiddenKing = (maxPlayers + 1) / 2;
        var archmother = maxPlayers / 2;
        return team == DeadlockTeam.HiddenKing ? hiddenKing : archmother;
    }

    private static int PositiveOrDefault(params int[] values)
    {
        foreach (var value in values)
        {
            if (value > 0)
            {
                return value;
            }
        }

        return 1;
    }

    private string GenerateRoomCode()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        while (true)
        {
            var chars = new char[6];
            for (var i = 0; i < chars.Length; i++)
            {
                chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
            }

            var code = new string(chars);
            if (!_rooms.ContainsKey(code))
            {
                return code;
            }
        }
    }

    private void Notify(string code) => RoomChanged?.Invoke(code);
}

public sealed class ModFileGenerator(IWebHostEnvironment? environment = null)
{
    public IReadOnlyList<GeneratedModFile> Generate(DraftRoom room)
    {
        var heroesDocument = room.DeadlockData.HeroesDocument.Clone();
        var abilitiesDocument = room.DeadlockData.AbilitiesDocument.Clone();
        abilitiesDocument.Root.Remove("_include");
        DraftedHeroCompatibility.PrepareAbilities(abilitiesDocument);

        foreach (var player in DraftTurnService.ActiveSlots(room).Where(player => !string.IsNullOrWhiteSpace(player.HeroKey)))
        {
            if (!heroesDocument.Root.TryGetValue(player.HeroKey!, out var heroValue) || heroValue is not Kv3Object heroObject)
            {
                throw new InvalidOperationException($"Drafted hero '{player.HeroKey}' is missing from heroes.vdata.");
            }

            if (!heroObject.TryGetValue("m_mapBoundAbilities", out var boundValue) || boundValue is not Kv3Object boundAbilities)
            {
                throw new InvalidOperationException($"Drafted hero '{player.HeroKey}' has no bound ability map.");
            }

            heroObject.Set("m_bDisabled", new Kv3Scalar(false));
            heroObject.Set("m_bPlayerSelectable", new Kv3Scalar(true));
            heroObject.Set("m_bInDevelopment", new Kv3Scalar(false));
            heroObject.Set("m_bAvailableInHeroLabs", new Kv3Scalar(false));

            // Keep the stock weapon if a runtime-created loadout omits an override.
            if (!string.IsNullOrWhiteSpace(player.Loadout.Weapon))
                boundAbilities.Set("ESlot_Weapon_Primary", new Kv3Scalar(player.Loadout.Weapon));
            var primary = DeadlockFileParser.GetString(boundAbilities, "ESlot_Weapon_Primary");
            var signatureAbilities = EnsureUnique(SlotAbilities(room, player, abilitiesDocument, primary), abilitiesDocument);
            DraftedHeroCompatibility.PrepareStrixResource(heroObject, signatureAbilities);
            DraftedHeroCompatibility.BindAlternateFire(boundAbilities, signatureAbilities, abilitiesDocument);

            for (var i = 0; i < signatureAbilities.Count; i++)
            {
                boundAbilities.Set($"ESlot_Signature_{i + 1}", new Kv3Scalar(signatureAbilities[i]));
            }
        }

        var files = new List<GeneratedModFile>
        {
            new("scripts/heroes.vdata", Kv3Writer.Write(heroesDocument)),
            new("scripts/abilities.vdata", Kv3Writer.Write(abilitiesDocument))
        };

        if (DraftTurnService.ActiveSlots(room).SelectMany(p => p.Loadout.PickedAbilityKeys())
            .Any(key => key is DraftedHeroCompatibility.LivingInk or AbilityDraft.Gameplay.HealingNeedlesWeapon.Ability))
            files.AddRange(AbilityVariantLocalisation.Generate(
                ExportAssetPath("Integration/dist/localization"), abilitiesDocument.Root.Keys));

        if (DraftTurnService.ActiveSlots(room).Any(p => p.Loadout.PickedAbilityKeys().Any()))
        {
            var companion = ExportAssetPath("Integration/dist/gameplay/AbilityDraft.Gameplay.dll");
            if (!File.Exists(companion))
                throw new InvalidOperationException("The server is missing its gameplay export companion. Rebuild the website with dotnet build or dotnet publish and keep the complete output folder.");
            files.Add(new("host/managed/plugins/AbilityDraft.Gameplay.dll", "", File.ReadAllBytes(companion)));
            files.Add(new("HOST-SETUP.txt", $"""
                Ability Draft gameplay compatibility — Deadlock build {AbilityDraft.Gameplay.GameplayBuild.GameBuild}, Deadworks {AbilityDraft.Gameplay.GameplayBuild.DeadworksVersion}

                Cross-hero abilities need their donor effects precached before map loading.
                Missing effects can freeze the server on an engine resource assertion.
                The helper also fixes native slot lookups for Danny's abilities, Healing Needles and Living Ink.
                The host must use Deadworks {AbilityDraft.Gameplay.GameplayBuild.DeadworksVersion} on Windows
                or Proton and copy host/managed/plugins/AbilityDraft.Gameplay.dll from this ZIP
                into game/bin/win64/managed/plugins before starting Deadworks.
                All participants must use the same generated VPK. Start the custom match with
                Deadworks, not the stock Deadlock executable. The helper verifies server.dll
                SHA256 before changing the affected in-memory calls; it does not modify DLLs on disk.
                A later game update requires a compatible helper. Check the server log for
                'Jettison Fuel, Living Ink and Healing Needles resolve their drafted dependencies by name'.
                Before joining, also confirm 'Explicit gameplay precache registered' appears in the log.
                The standalone helper must also log 'Standalone gameplay precache registered' for donor heroes.

                Do not install this standalone helper alongside AbilityDraft.Deadworks.dll:
                the complete Ability Draft integration already includes the same fix.
                """));
        }

        return files;
    }

    private string ExportAssetPath(string relativePath)
    {
        var contentPath = Path.Combine(environment?.ContentRootPath ?? Directory.GetCurrentDirectory(), relativePath);
        return File.Exists(contentPath) || Directory.Exists(contentPath) ? contentPath : Path.Combine(AppContext.BaseDirectory, relativePath);
    }

    private static IReadOnlyList<string> SlotAbilities(DraftRoom room, DraftPlayerSlot player, Kv3Document abilitiesDocument, string primary)
    {
        var chess = DraftedHeroCompatibility.HasChessPieces(player.Loadout.PickedAbilityKeys());
        string Controls(string key, int slot) => key switch
        {
            DraftedHeroCompatibility.LivingInk => chess ? DraftedHeroCompatibility.InkWithoutDrawing : DraftedHeroCompatibility.InkForSlot(slot),
            AbilityDraft.Gameplay.HealingNeedlesWeapon.Ability => DraftedHeroCompatibility.HealingNeedlesForWeapon(abilitiesDocument, primary),
            _ => key
        };
        if (!room.Config.FlexibleUltimateSlots)
        {
            return [
                EnsureType(Controls(player.Loadout.RegularAbilities.ElementAtOrDefault(0) ?? string.Empty, 1), "EAbilityType_Signature", "signature", abilitiesDocument),
                EnsureType(Controls(player.Loadout.RegularAbilities.ElementAtOrDefault(1) ?? string.Empty, 2), "EAbilityType_Signature", "signature", abilitiesDocument),
                EnsureType(Controls(player.Loadout.RegularAbilities.ElementAtOrDefault(2) ?? string.Empty, 3), "EAbilityType_Signature", "signature", abilitiesDocument),
                EnsureType(Controls(player.Loadout.Ultimate ?? string.Empty, 4), "EAbilityType_Ultimate", "ultimate", abilitiesDocument)
            ];
        }

        var slotAbilities = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            var ability = Controls(player.Loadout.RegularAbilities.ElementAtOrDefault(i) ?? string.Empty, i + 1);
            slotAbilities.Add(i == 3
                ? EnsureType(ability, "EAbilityType_Ultimate", "ultimate", abilitiesDocument)
                : EnsureType(ability, "EAbilityType_Signature", "signature", abilitiesDocument));
        }

        return slotAbilities;
    }

    private static string EnsureType(string abilityName, string abilityType, string suffix, Kv3Document abilitiesDocument)
    {
        if (string.IsNullOrWhiteSpace(abilityName) ||
            !abilitiesDocument.Root.TryGetValue(abilityName, out var value) || value is not Kv3Object abilityObject)
            throw new InvalidOperationException($"Drafted ability '{abilityName}' is missing from abilities.vdata.");

        if (string.Equals(DeadlockFileParser.GetString(abilityObject, "m_eAbilityType"), abilityType, StringComparison.Ordinal))
        {
            return abilityName;
        }

        return CloneAbility(abilityName, suffix, abilityType, abilitiesDocument);
    }

    private static List<string> EnsureUnique(IReadOnlyList<string> abilities, Kv3Document abilitiesDocument)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        var output = new List<string>();
        foreach (var ability in abilities)
        {
            if (used.Add(ability))
            {
                output.Add(ability);
                continue;
            }

            var generatedName = CloneAbility(ability, "duplicate", null, abilitiesDocument);
            used.Add(generatedName);
            output.Add(generatedName);
        }

        return output;
    }

    private static string CloneAbility(string sourceAbility, string purpose, string? abilityType, Kv3Document document)
    {
        if (!document.Root.TryGetValue(sourceAbility, out var source) || source is not Kv3Object)
            throw new InvalidOperationException($"Cannot clone missing ability '{sourceAbility}'.");
        // Copy the native class and nested modifiers under an unused name.
        var obj = (Kv3Object)source.Clone();
        if (!string.IsNullOrWhiteSpace(abilityType))
        {
            obj.Set("m_eAbilityType", new Kv3Scalar(abilityType));
        }

        var index = 1;
        string key;
        do { key = $"{sourceAbility}_abilitydraft_{purpose}_{index++}"; }
        while (document.Root.ContainsKey(key));
        document.Root.Set(key, obj);
        return key;
    }

}

public sealed class ZipExportService
{
    public byte[] CreateZip(IEnumerable<GeneratedModFile> files)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in files)
            {
                var entry = archive.CreateEntry(SafeZipEntryName(file.Path), CompressionLevel.Optimal);
                using var stream = entry.Open();
                if (file.BinaryContent is { } bytes) { stream.Write(bytes); continue; }
                using var writer = new StreamWriter(stream, Encoding.UTF8);
                writer.Write(file.Content);
            }
        }

        return memory.ToArray();
    }

    private static string SafeZipEntryName(string path)
    {
        var normalized = path.Replace('\\', '/').TrimStart('/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(segment => segment == ".."))
        {
            throw new InvalidOperationException($"Unsafe generated file path: {path}");
        }

        return string.Join('/', segments);
    }
}

public sealed class DeadPackerService(IOptions<DeadPackerOptions> options, IWebHostEnvironment environment)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public DeadPackerStatus GetStatus()
    {
        var config = GetEffectiveOptions();
        var executablePath = Resolve(config.ExecutablePath);
        var resourceCompilerPath = Resolve(config.ResourceCompilerPath);
        var gameRootPath = string.IsNullOrWhiteSpace(config.GameRootPath) ? string.Empty : Resolve(config.GameRootPath);
        var gameRootValidation = ValidateGameRootPath(gameRootPath);
        var addonContentDirectory = Resolve(config.AddonContentDirectory);
        var addonGameDirectory = Resolve(config.AddonGameDirectory);
        var outputPath = Resolve(config.OutputVpkPath);
        var outputDirectory = Path.GetDirectoryName(outputPath) ?? environment.ContentRootPath;
        var logDirectory = PackingLogDirectory(outputDirectory);
        var roomDirectory = Path.Combine(outputDirectory, "Rooms");
        var lastLogPath = LatestPackingLog(logDirectory, roomDirectory);
        var diagnostics = BuildDiagnostics(
            config,
            executablePath,
            resourceCompilerPath,
            gameRootPath,
            gameRootValidation.MissingItems,
            logDirectory);

        return new DeadPackerStatus(
            config.Enabled,
            executablePath,
            File.Exists(executablePath),
            resourceCompilerPath,
            File.Exists(resourceCompilerPath),
            gameRootPath,
            !string.IsNullOrWhiteSpace(gameRootPath),
            Directory.Exists(gameRootPath),
            gameRootValidation.IsValid,
            gameRootValidation.MissingItems,
            addonContentDirectory,
            Directory.Exists(addonContentDirectory),
            addonGameDirectory,
            Directory.Exists(addonGameDirectory),
            outputDirectory,
            Directory.Exists(outputDirectory),
            lastLogPath,
            ReadLogPreview(lastLogPath),
            diagnostics);
    }

    public string TestTools()
    {
        var status = GetStatus();
        var builder = new StringBuilder();
        builder.AppendLine($"DeadPacker enabled: {status.Enabled}");
        builder.AppendLine($"DeadPacker.exe: {(status.ExecutableExists ? "found" : "missing")} - {status.ExecutablePath}");
        builder.AppendLine($"resourcecompiler.exe: {(status.ResourceCompilerExists ? "found" : "missing")} - {status.ResourceCompilerPath}");
        builder.AppendLine($"Deadlock Reduced CSDK root: {(status.GameRootValid ? "valid" : status.GameRootExists ? "incomplete" : status.GameRootConfigured ? "missing" : "not configured")} - {(string.IsNullOrWhiteSpace(status.GameRootPath) ? "(blank)" : status.GameRootPath)}");
        foreach (var missing in status.GameRootMissingItems)
        {
            builder.AppendLine($"Deadlock Reduced CSDK root missing: {missing}");
        }

        var compilerSupportFile = FindCompilerSupportFile(status.ResourceCompilerPath);
        builder.AppendLine($"resourcecompiler support file: {(compilerSupportFile is not null ? "found" : "missing")} - {compilerSupportFile ?? Path.Combine(Path.GetDirectoryName(status.ResourceCompilerPath) ?? environment.ContentRootPath, "assettypes_common.txt")}");
        var modToolsFile = FindModToolsFile(status.ResourceCompilerPath, status.AddonGameDirectory, status.GameRootPath);
        builder.AppendLine($"modtools.dll: {(modToolsFile is not null ? "found" : "missing")} - {modToolsFile ?? ExpectedModToolsPath(status.ResourceCompilerPath, status.AddonGameDirectory, status.GameRootPath)}");
        builder.AppendLine($"Addon content directory: {(status.AddonContentDirectoryExists ? "exists" : "missing")} - {status.AddonContentDirectory}");
        builder.AppendLine($"Addon game directory: {(status.AddonGameDirectoryExists ? "exists" : "missing")} - {status.AddonGameDirectory}");
        builder.AppendLine($"Output directory: {(status.OutputDirectoryExists ? "exists" : "missing")} - {status.OutputDirectory}");
        if (status.Diagnostics.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("Diagnostics:");
            foreach (var diagnostic in status.Diagnostics)
            {
                builder.AppendLine($"[{diagnostic.Severity}] {diagnostic.Message}");
                builder.AppendLine($"Path: {diagnostic.Path ?? "(n/a)"}");
                builder.AppendLine($"Fix: {diagnostic.Fix}");
            }
        }

        var logPath = Path.Combine(PackingLogDirectory(status.OutputDirectory), "tool-test.log");
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        File.WriteAllText(logPath, builder.ToString(), Encoding.UTF8);
        return logPath;
    }

    public DeadPackerStatus SaveGameRootPath(string path)
    {
        var trimmed = path.Trim().Trim('"');
        var resolved = string.IsNullOrWhiteSpace(trimmed) ? string.Empty : Resolve(trimmed);
        var validation = ValidateGameRootPath(resolved);
        if (!validation.IsValid)
        {
            throw new InvalidOperationException($"Invalid Deadlock Reduced CSDK folder. Missing: {string.Join(", ", validation.MissingItems)}");
        }

        var effective = GetEffectiveOptions();
        var settingsPath = ServerSettingsPath(effective);
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        var settings = LoadServerSettings(effective);
        settings.GameRootPath = resolved;
        File.WriteAllText(settingsPath, JsonSerializer.Serialize(settings, JsonOptions), Encoding.UTF8);
        return GetStatus();
    }

    public DeadPackerResult TryCreateVpk(string roomCode, IReadOnlyList<GeneratedModFile> files)
    {
        var config = GetEffectiveOptions();
        var safeRoomCode = SafeToken(roomCode);
        var generatedRoomDirectory = GeneratedRoomDirectory(config, safeRoomCode);
        var packingRoomDirectory = PackingRoomDirectory(safeRoomCode);
        var outputPath = Path.Combine(generatedRoomDirectory, $"{SafeToken(config.AddonName)}_{safeRoomCode}.vpk");
        var outputDirectory = generatedRoomDirectory;
        var logPath = Path.Combine(generatedRoomDirectory, "packing.log");
        var log = new StringBuilder();
        var stdoutBuilder = new StringBuilder();
        var stderrBuilder = new StringBuilder();
        var stdoutLock = new object();
        var stderrLock = new object();
        var runCompleted = false;
        var runCompletedLock = new object();

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            log.AppendLine($"Deadlock Ability Draft packing log");
            log.AppendLine($"Room: {safeRoomCode}");
            log.AppendLine($"Started UTC: {DateTime.UtcNow:O}");

            if (!config.Enabled)
            {
                log.AppendLine("DeadPacker is disabled in appsettings.json. Raw ZIP generation still succeeded.");
                File.WriteAllText(logPath, log.ToString(), Encoding.UTF8);
                return new DeadPackerResult(false, null, null, logPath, null);
            }

            var executablePath = Resolve(config.ExecutablePath);
            var resourceCompilerPath = Resolve(config.ResourceCompilerPath);
            var addonName = string.IsNullOrWhiteSpace(config.AddonName) ? "deadlock_ability_draft" : SafeToken(config.AddonName);
            var addonContentDirectory = Path.Combine(packingRoomDirectory, "content", "citadel_addons", addonName);
            var addonGameDirectory = Path.Combine(packingRoomDirectory, "game", "citadel_addons", addonName);
            var gameRootPath = string.IsNullOrWhiteSpace(config.GameRootPath) ? null : Resolve(config.GameRootPath);
            var tomlPath = Path.Combine(generatedRoomDirectory, "deadpacker.toml");

            if (!File.Exists(executablePath))
            {
                return Fail($"Missing DeadPacker.exe at {executablePath}");
            }

            if (!File.Exists(resourceCompilerPath))
            {
                return Fail($"Missing resourcecompiler.exe at {resourceCompilerPath}");
            }

            var gameRootValidation = ValidateGameRootPath(gameRootPath ?? string.Empty);
            if (!gameRootValidation.IsValid)
            {
                var missing = gameRootValidation.MissingItems.Count == 0 ? "Deadlock Reduced CSDK path is not configured." : string.Join(", ", gameRootValidation.MissingItems);
                return Fail($"Invalid Deadlock Reduced CSDK folder. {missing}");
            }

            var compilerSupportFile = FindCompilerSupportFile(resourceCompilerPath);
            if (compilerSupportFile is null)
            {
                log.AppendLine($"WARNING: resourcecompiler support file is missing near: {resourceCompilerPath}");
                log.AppendLine("If compilation fails with assettypes_common.txt, configure ResourceCompilerPath to a complete Source 2 tools/bin folder.");
            }
            else
            {
                log.AppendLine($"Using resourcecompiler support file: {compilerSupportFile}");
            }

            Directory.CreateDirectory(addonContentDirectory);
            Directory.CreateDirectory(addonGameDirectory);
            Directory.CreateDirectory(outputDirectory);
            EnsurePackingGameInfo(addonGameDirectory, addonName, gameRootPath, log);
            WriteGeneratedFiles(addonContentDirectory, files, log);
            var compileResult = RunResourceCompiler(resourceCompilerPath, addonContentDirectory, addonGameDirectory, gameRootPath!, log);
            if (!compileResult.Success)
            {
                return Fail(compileResult.Error);
            }

            // Localization is plain text at runtime, so it bypasses the
            // resource compiler and is copied after the compiled output reset.
            foreach (var file in files.Where(f => f.Path.StartsWith(AbilityVariantLocalisation.ResourcePath, StringComparison.Ordinal) && f.Path.EndsWith(".txt", StringComparison.Ordinal)))
            {
                var target = Path.GetFullPath(Path.Combine(addonGameDirectory, SafeRelativePath(file.Path)));
                if (!IsPathWithinRoot(target, Path.GetFullPath(addonGameDirectory))) throw new InvalidOperationException("Unsafe localization output path.");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllText(target, file.Content, Encoding.UTF8);
                log.AppendLine($"Included gameplay localization: {file.Path}");
            }

            File.WriteAllText(tomlPath, BuildPackToml(addonGameDirectory, outputPath), Encoding.UTF8);
            log.AppendLine($"Generated TOML: {tomlPath}");
            log.AppendLine($"Output VPK: {outputPath}");

            if (File.Exists(outputPath))
            {
                File.Delete(outputPath);
            }

            var processInfo = new ProcessStartInfo
            {
                FileName = executablePath,
                WorkingDirectory = Path.GetDirectoryName(resourceCompilerPath) ?? environment.ContentRootPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            processInfo.ArgumentList.Add(tomlPath);
            ApplySource2ToolEnvironment(processInfo, resourceCompilerPath, addonGameDirectory, gameRootPath, log);

            using var process = new Process
            {
                StartInfo = processInfo,
                EnableRaisingEvents = true
            };
            var runCompletedSeenUtc = DateTime.MinValue;
            process.OutputDataReceived += (_, eventArgs) =>
            {
                if (eventArgs.Data is null)
                {
                    return;
                }

                lock (stdoutLock)
                {
                    stdoutBuilder.AppendLine(eventArgs.Data);
                }

                if (eventArgs.Data.Contains("Done!", StringComparison.OrdinalIgnoreCase) &&
                    eventArgs.Data.Contains("ENTER", StringComparison.OrdinalIgnoreCase))
                {
                    lock (runCompletedLock)
                    {
                        runCompleted = true;
                    }
                }
            };
            process.ErrorDataReceived += (_, eventArgs) =>
            {
                if (eventArgs.Data is null)
                {
                    return;
                }

                lock (stderrLock)
                {
                    stderrBuilder.AppendLine(eventArgs.Data);
                }
            };

            if (!process.Start())
            {
                return Fail("Could not start DeadPacker.exe.");
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            var processExited = false;
            var outputDetected = false;
            var deadlineUtc = DateTime.UtcNow.AddMinutes(10);
            var lastOutputLength = -1L;
            var outputStableSinceUtc = DateTime.MinValue;

            while (DateTime.UtcNow < deadlineUtc)
            {
                if (File.Exists(outputPath))
                {
                    var length = new FileInfo(outputPath).Length;
                    if (length > 0 && length == lastOutputLength)
                    {
                        if (DateTime.UtcNow - outputStableSinceUtc >= TimeSpan.FromSeconds(1))
                        {
                            outputDetected = true;
                            break;
                        }
                    }
                    else
                    {
                        lastOutputLength = length;
                        outputStableSinceUtc = DateTime.UtcNow;
                    }
                }

                if (process.WaitForExit(500))
                {
                    processExited = true;
                    break;
                }

                if (RunCompleted())
                {
                    if (runCompletedSeenUtc == DateTime.MinValue)
                    {
                        runCompletedSeenUtc = DateTime.UtcNow;
                    }
                    else if (DateTime.UtcNow - runCompletedSeenUtc >= TimeSpan.FromSeconds(1))
                    {
                        break;
                    }
                }
            }

            if (!processExited && outputDetected)
            {
                log.AppendLine("VPK output appeared. Stopping DeadPacker because the upstream tool waits for interactive ENTER after a run.");
                TryKill(process);
                processExited = process.WaitForExit(5000);
            }
            else if (!processExited && RunCompleted())
            {
                log.AppendLine("DeadPacker reached its interactive completion prompt without creating the expected VPK. Stopping it so the failure can be reported.");
                TryKill(process);
                processExited = process.WaitForExit(5000);
            }

            if (!processExited)
            {
                TryKill(process);
                AppendProcessOutput();
                return Fail("DeadPacker timed out after 10 minutes.");
            }

            process.WaitForExit();
            AppendProcessOutput();

            var hasVpk = File.Exists(outputPath) && new FileInfo(outputPath).Length > 0;
            var compileFailed = ProcessIndicatesCompileFailure();
            log.AppendLine();
            log.AppendLine($"DeadPacker exit code: {process.ExitCode}");

            if (compileFailed)
            {
                var processError = ProcessErrorSummary();
                return Fail(string.IsNullOrWhiteSpace(processError)
                    ? "DeadPacker compile step failed."
                    : $"DeadPacker compile step failed. {processError}");
            }

            if (process.ExitCode != 0 && !hasVpk)
            {
                return Fail($"DeadPacker exited with code {process.ExitCode}.");
            }

            if (!hasVpk)
            {
                var processError = ProcessErrorSummary();
                return Fail(string.IsNullOrWhiteSpace(processError)
                    ? $"DeadPacker completed but no VPK was found at {outputPath}."
                    : $"DeadPacker completed but no VPK was found at {outputPath}. {processError}");
            }

            log.AppendLine($"Finished UTC: {DateTime.UtcNow:O}");
            File.WriteAllText(logPath, log.ToString(), Encoding.UTF8);
            return new DeadPackerResult(true, outputPath, File.ReadAllBytes(outputPath), logPath, null);
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }

        DeadPackerResult Fail(string error)
        {
            log.AppendLine($"ERROR: {error}");
            log.AppendLine($"Finished UTC: {DateTime.UtcNow:O}");
            File.WriteAllText(logPath, log.ToString(), Encoding.UTF8);
            return new DeadPackerResult(false, null, null, logPath, error);
        }

        void AppendProcessOutput()
        {
            var (stdout, stderr) = ProcessOutput();

            log.AppendLine();
            log.AppendLine("=== DeadPacker stdout ===");
            log.AppendLine(stdout);
            log.AppendLine("=== DeadPacker stderr ===");
            log.AppendLine(stderr);
        }

        (string Stdout, string Stderr) ProcessOutput()
        {
            string stdout;
            string stderr;
            lock (stdoutLock)
            {
                stdout = stdoutBuilder.ToString();
            }

            lock (stderrLock)
            {
                stderr = stderrBuilder.ToString();
            }

            return (stdout, stderr);
        }

        string? ProcessErrorSummary()
        {
            var (stdout, stderr) = ProcessOutput();
            var lines = (stdout + Environment.NewLine + stderr)
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            string[] priorityPatterns =
            [
                "Failed to load asset config file",
                "Unable to load module modtools",
                "Application unable to load gameinfo",
                "Can't find",
                "AppSystemDict",
                "ERROR",
                "failed"
            ];

            return priorityPatterns
                .Select(pattern => lines.FirstOrDefault(line => line.Contains(pattern, StringComparison.OrdinalIgnoreCase)))
                .FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));
        }

        bool ProcessIndicatesCompileFailure()
        {
            var (stdout, stderr) = ProcessOutput();
            var output = stdout + Environment.NewLine + stderr;
            return output.Contains("Failed to compile", StringComparison.OrdinalIgnoreCase) ||
                   output.Contains("AppSystemDict: Error", StringComparison.OrdinalIgnoreCase) ||
                   output.Contains("Unable to load module", StringComparison.OrdinalIgnoreCase) ||
                   output.Contains("Failed to load asset config file", StringComparison.OrdinalIgnoreCase);
        }

        bool RunCompleted()
        {
            lock (runCompletedLock)
            {
                return runCompleted;
            }
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }
    }

    private static (bool Success, string Error) RunResourceCompiler(
        string resourceCompilerPath,
        string addonContentDirectory,
        string addonGameDirectory,
        string gameRootPath,
        StringBuilder log)
    {
        var outputRoot = Path.GetFullPath(addonGameDirectory);
        if (Directory.Exists(outputRoot))
        {
            DeleteDirectoryContents(outputRoot);
        }

        var processInfo = new ProcessStartInfo
        {
            FileName = resourceCompilerPath,
            WorkingDirectory = Path.GetDirectoryName(resourceCompilerPath) ?? Environment.CurrentDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        processInfo.ArgumentList.Add("-r");
        processInfo.ArgumentList.Add("-i");
        processInfo.ArgumentList.Add(Path.Combine(addonContentDirectory.TrimEnd('\\', '/'), "**"));
        processInfo.ArgumentList.Add("-danger_mode_ignore_schema_mismatches");
        ApplySource2ToolEnvironment(processInfo, resourceCompilerPath, addonGameDirectory, gameRootPath, log);

        using var process = Process.Start(processInfo);
        if (process is null)
        {
            return (false, "Could not start resourcecompiler.exe.");
        }

        // Read both pipes concurrently so neither can block compilation.
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(180000))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            log.AppendLine(stdoutTask.GetAwaiter().GetResult());
            log.AppendLine(stderrTask.GetAwaiter().GetResult());
            return (false, "Resource compilation timed out after three minutes.");
        }
        var stdout = stdoutTask.GetAwaiter().GetResult();
        var stderr = stderrTask.GetAwaiter().GetResult();

        log.AppendLine();
        log.AppendLine("=== resourcecompiler stdout ===");
        log.AppendLine(stdout);
        log.AppendLine("=== resourcecompiler stderr ===");
        log.AppendLine(stderr);
        log.AppendLine($"resourcecompiler exit code: {process.ExitCode}");

        if (process.ExitCode == 0)
        {
            return (true, string.Empty);
        }

        var summary = FirstInterestingLine(stdout + Environment.NewLine + stderr);
        return (false, string.IsNullOrWhiteSpace(summary)
            ? $"resourcecompiler failed with exit code {process.ExitCode}."
            : $"resourcecompiler failed. {summary}");
    }

    private static string? FirstInterestingLine(string output)
    {
        string[] patterns =
        [
            "RESOURCE COMPILE ERROR",
            "Unable to load module",
            "Missing file",
            "Failed",
            "ERROR"
        ];

        var lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return patterns
            .Select(pattern => lines.FirstOrDefault(line => line.Contains(pattern, StringComparison.OrdinalIgnoreCase)))
            .FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));
    }

    private static void DeleteDirectoryContents(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            File.Delete(file);
        }

        foreach (var child in Directory.EnumerateDirectories(directory, "*", SearchOption.AllDirectories)
                     .OrderByDescending(path => path.Length))
        {
            if (!Directory.EnumerateFileSystemEntries(child).Any())
            {
                Directory.Delete(child);
            }
        }
    }

    private static void ApplySource2ToolEnvironment(
        ProcessStartInfo processInfo,
        string resourceCompilerPath,
        string addonGameDirectory,
        string? gameRootPath,
        StringBuilder log)
    {
        var toolPaths = Source2ToolSearchDirectories(resourceCompilerPath, addonGameDirectory, gameRootPath)
            .Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (toolPaths.Count == 0)
        {
            return;
        }

        processInfo.Environment.TryGetValue("PATH", out var existingPath);
        existingPath = string.IsNullOrWhiteSpace(existingPath)
            ? Environment.GetEnvironmentVariable("PATH") ?? string.Empty
            : existingPath;
        processInfo.Environment["PATH"] = string.Join(Path.PathSeparator, toolPaths.Concat([existingPath]));

        log.AppendLine("Source 2 DLL search paths added for DeadPacker/resourcecompiler:");
        foreach (var path in toolPaths)
        {
            log.AppendLine($"- {path}");
        }
    }

    private static IEnumerable<string> Source2ToolSearchDirectories(string resourceCompilerPath, string addonGameDirectory, string? gameRootPath)
    {
        var compilerDirectory = Path.GetDirectoryName(resourceCompilerPath);
        if (!string.IsNullOrWhiteSpace(compilerDirectory))
        {
            yield return compilerDirectory;

            var parent = Directory.GetParent(compilerDirectory)?.FullName;
            if (!string.IsNullOrWhiteSpace(parent))
            {
                yield return parent;
            }
        }

        foreach (var root in Source2GameRoots(resourceCompilerPath, addonGameDirectory, gameRootPath))
        {
            yield return Path.Combine(root, "bin_tools", "win64");
            yield return Path.Combine(root, "bin_tools");
            yield return Path.Combine(root, "bin", "win64");
            yield return Path.Combine(root, "bin");
            yield return Path.Combine(root, "citadel", "bin", "win64");
            yield return Path.Combine(root, "citadel", "bin");
            yield return Path.Combine(root, "core", "bin", "win64");
            yield return Path.Combine(root, "core", "bin");
        }
    }

    private static IEnumerable<string> Source2GameRoots(string resourceCompilerPath, string addonGameDirectory, string? gameRootPath)
    {
        if (!string.IsNullOrWhiteSpace(gameRootPath))
        {
            yield return Path.GetFullPath(gameRootPath);
        }

        var compilerRoot = FindGameRootFromPath(Path.GetDirectoryName(resourceCompilerPath));
        if (!string.IsNullOrWhiteSpace(compilerRoot))
        {
            yield return compilerRoot;
        }

        var addonRoot = FindGameRootFromPath(addonGameDirectory);
        if (!string.IsNullOrWhiteSpace(addonRoot))
        {
            yield return addonRoot;
        }
    }

    private static string? FindGameRootFromPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var directory = Directory.Exists(path)
            ? new DirectoryInfo(Path.GetFullPath(path))
            : Directory.GetParent(Path.GetFullPath(path));
        while (directory is not null)
        {
            if (string.Equals(directory.Name, "game", StringComparison.OrdinalIgnoreCase))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        return null;
    }

    private static string? FindCompilerSupportFile(string resourceCompilerPath)
    {
        var compilerDirectory = Path.GetDirectoryName(resourceCompilerPath);
        if (string.IsNullOrWhiteSpace(compilerDirectory))
        {
            return null;
        }

        var candidates = new[]
        {
            Path.Combine(compilerDirectory, "assettypes_common.txt"),
            Path.Combine(Directory.GetParent(compilerDirectory)?.FullName ?? compilerDirectory, "assettypes_common.txt")
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    private static string? FindModToolsFile(string resourceCompilerPath, string addonGameDirectory, string? gameRootPath)
    {
        var compilerDirectory = Path.GetDirectoryName(resourceCompilerPath) ?? string.Empty;
        var candidates = new List<string>
        {
            Path.Combine(compilerDirectory, "modtools.dll")
        };

        foreach (var root in Source2GameRoots(resourceCompilerPath, addonGameDirectory, gameRootPath)
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            candidates.Add(Path.Combine(root, "citadel", "bin", "win64", "modtools.dll"));
            candidates.Add(Path.Combine(root, "bin_tools", "win64", "modtools.dll"));
            candidates.Add(Path.Combine(root, "bin", "win64", "modtools.dll"));
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    private static string ExpectedModToolsPath(string resourceCompilerPath, string addonGameDirectory, string? gameRootPath)
    {
        var root = Source2GameRoots(resourceCompilerPath, addonGameDirectory, gameRootPath).FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(root))
        {
            return Path.Combine(root, "citadel", "bin", "win64", "modtools.dll");
        }

        return Path.Combine(Path.GetDirectoryName(resourceCompilerPath) ?? string.Empty, "modtools.dll");
    }

    private DeadPackerOptions GetEffectiveOptions()
    {
        var configured = options.Value;
        var settings = LoadServerSettings(configured);
        return new DeadPackerOptions
        {
            Enabled = configured.Enabled,
            ExecutablePath = configured.ExecutablePath,
            ResourceCompilerPath = configured.ResourceCompilerPath,
            AddonName = configured.AddonName,
            GameRootPath = string.IsNullOrWhiteSpace(settings.GameRootPath) ? configured.GameRootPath : settings.GameRootPath,
            AddonContentDirectory = configured.AddonContentDirectory,
            AddonGameDirectory = configured.AddonGameDirectory,
            OutputVpkPath = configured.OutputVpkPath
        };
    }

    private DeadPackerServerSettings LoadServerSettings(DeadPackerOptions config)
    {
        var path = ServerSettingsPath(config);
        if (!File.Exists(path))
        {
            return new DeadPackerServerSettings();
        }

        try
        {
            return JsonSerializer.Deserialize<DeadPackerServerSettings>(File.ReadAllText(path), JsonOptions) ?? new DeadPackerServerSettings();
        }
        catch
        {
            return new DeadPackerServerSettings();
        }
    }

    private string ServerSettingsPath(DeadPackerOptions config)
    {
        var outputPath = Resolve(config.OutputVpkPath);
        var outputDirectory = Path.GetDirectoryName(outputPath) ?? environment.ContentRootPath;
        return Path.Combine(outputDirectory, "deadpacker_server_config.json");
    }

    private static GameRootValidation ValidateGameRootPath(string? path)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(path))
        {
            missing.Add("Deadlock Reduced CSDK path is not configured.");
            return new GameRootValidation(false, missing);
        }

        if (!Directory.Exists(path))
        {
            missing.Add($"Folder does not exist: {path}");
            return new GameRootValidation(false, missing);
        }

        var expected = new[]
        {
            Path.Combine(path, "citadel"),
            Path.Combine(path, "citadel", "gameinfo.gi"),
            Path.Combine(path, "core"),
            Path.Combine(path, "bin")
        };

        foreach (var item in expected)
        {
            if (!Directory.Exists(item) && !File.Exists(item))
            {
                missing.Add(item);
            }
        }

        return new GameRootValidation(missing.Count == 0, missing);
    }

    private IReadOnlyList<PackingDiagnostic> BuildDiagnostics(
        DeadPackerOptions config,
        string executablePath,
        string resourceCompilerPath,
        string gameRootPath,
        IReadOnlyList<string> gameRootMissingItems,
        string logDirectory)
    {
        var diagnostics = new List<PackingDiagnostic>();

        if (config.Enabled && !File.Exists(executablePath))
        {
            diagnostics.Add(new PackingDiagnostic(
                "Error",
                "DeadPacker.exe is missing.",
                executablePath,
                "Build or publish DeadPacker into Tools/DeadPacker, or update DeadPacker:ExecutablePath."));
        }

        if (!File.Exists(resourceCompilerPath))
        {
            diagnostics.Add(new PackingDiagnostic(
                "Error",
                "resourcecompiler.exe is missing.",
                resourceCompilerPath,
                "Set DeadPacker:ResourceCompilerPath to a complete Source 2 tools resourcecompiler.exe."));
        }
        else
        {
            AddCompilerFileDiagnostics(resourceCompilerPath, Resolve(config.AddonGameDirectory), gameRootPath, diagnostics);
        }

        foreach (var missing in gameRootMissingItems)
        {
            diagnostics.Add(new PackingDiagnostic(
                "Error",
                "Deadlock Reduced CSDK folder is not configured correctly.",
                string.IsNullOrWhiteSpace(gameRootPath) ? null : gameRootPath,
                $"Select the Deadlock Reduced CSDK game folder. Missing: {missing}"));
        }

        foreach (var logPath in RecentPackingLogs(logDirectory, Path.Combine(Path.GetDirectoryName(Resolve(config.OutputVpkPath)) ?? environment.ContentRootPath, "Rooms")))
        {
            diagnostics.AddRange(ParsePackingLog(logPath, resourceCompilerPath, Resolve(config.AddonGameDirectory), gameRootPath));
        }

        return diagnostics
            .GroupBy(item => $"{item.Severity}|{item.Message}|{item.Path}", StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
    }

    private static void AddCompilerFileDiagnostics(string resourceCompilerPath, string addonGameDirectory, string? gameRootPath, List<PackingDiagnostic> diagnostics)
    {
        var compilerDirectory = Path.GetDirectoryName(resourceCompilerPath) ?? string.Empty;
        var requiredFiles = new[]
        {
            "resourcecompiler.exe",
            "resourcecompiler.dll",
            "schemasystem.dll",
            "filesystem_stdio.dll",
            "tier0.dll"
        };

        foreach (var fileName in requiredFiles)
        {
            var path = Path.Combine(compilerDirectory, fileName);
            if (!File.Exists(path))
            {
                diagnostics.Add(new PackingDiagnostic(
                    "Error",
                    $"{fileName} is missing from the resourcecompiler folder.",
                    path,
                    "Point ResourceCompilerPath at the real Source 2 tools/bin folder, not a partial copied executable."));
            }
        }

        var supportFile = FindCompilerSupportFile(resourceCompilerPath);
        if (supportFile is null)
        {
            diagnostics.Add(new PackingDiagnostic(
                "Error",
                "assettypes_common.txt is missing from the resourcecompiler tool tree.",
                Path.Combine(compilerDirectory, "assettypes_common.txt"),
                "Point ResourceCompilerPath at a complete Reduced_CSDK_12 game/bin_tools/win64 compiler. In reduced SDKs this file is commonly one folder above win64."));
        }

        var modToolsPath = FindModToolsFile(resourceCompilerPath, addonGameDirectory, gameRootPath);
        if (modToolsPath is null)
        {
            diagnostics.Add(new PackingDiagnostic(
                "Warning",
                "modtools.dll was not found in the Source 2 tool/game DLL paths.",
                ExpectedModToolsPath(resourceCompilerPath, addonGameDirectory, gameRootPath),
                "Use a full Reduced_CSDK_12 style tree. DeadPacker expects resourcecompiler under game/bin_tools/win64 and modtools.dll under game/citadel/bin/win64."));
        }
    }

    private static IEnumerable<PackingDiagnostic> ParsePackingLog(string logPath, string resourceCompilerPath, string addonGameDirectory, string? gameRootPath)
    {
        string text;
        try
        {
            text = File.ReadAllText(logPath);
        }
        catch
        {
            yield break;
        }

        if (text.Contains("Unable to load module modtools", StringComparison.OrdinalIgnoreCase))
        {
            yield return new PackingDiagnostic(
                "Error",
                "resourcecompiler could not load modtools.",
                FindModToolsFile(resourceCompilerPath, addonGameDirectory, gameRootPath) ?? ExpectedModToolsPath(resourceCompilerPath, addonGameDirectory, gameRootPath),
                "Use the Reduced_CSDK_12 layout for packing: resourcecompiler from game/bin_tools/win64, addon content under content/citadel_addons, and addon game output under game/citadel_addons. Do not copy only bin_tools into this project.");
        }

        if (text.Contains("assettypes_common.txt", StringComparison.OrdinalIgnoreCase))
        {
            yield return new PackingDiagnostic(
                "Error",
                "resourcecompiler is missing assettypes_common.txt.",
                FindCompilerSupportFile(resourceCompilerPath) ?? Path.Combine(Path.GetDirectoryName(resourceCompilerPath) ?? string.Empty, "assettypes_common.txt"),
                "Set ResourceCompilerPath to a complete Source 2 tools/bin folder; copying only resourcecompiler.exe is not enough.");
        }

        if (text.Contains("Application unable to load gameinfo", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Failed to parse KeyValues", StringComparison.OrdinalIgnoreCase))
        {
            yield return new PackingDiagnostic(
                "Error",
                "resourcecompiler could not load or parse gameinfo.gi.",
                logPath,
                "Set the path to the Deadlock Reduced CSDK game folder. The app will regenerate a no-BOM temporary gameinfo.gi.");
        }

        if (text.Contains("Exit code: 1", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("DeadPacker exited with code 1", StringComparison.OrdinalIgnoreCase))
        {
            yield return new PackingDiagnostic(
                "Error",
                "The compile or pack step exited with code 1.",
                logPath,
                "Open the packing log shown below; the first compiler error usually names the missing tool or invalid generated file.");
        }
    }

    private sealed record GameRootValidation(bool IsValid, IReadOnlyList<string> MissingItems);

    private static void EnsurePackingGameInfo(string addonGameDirectory, string addonName, string? gameRootPath, StringBuilder log)
    {
        var addonDirectory = new DirectoryInfo(Path.GetFullPath(addonGameDirectory));
        var current = addonDirectory;
        while (current is not null && !string.Equals(current.Name, "game", StringComparison.OrdinalIgnoreCase))
        {
            current = current.Parent;
        }

        var gameRoot = current?.FullName ?? Path.GetFullPath(Path.Combine(addonGameDirectory, "..", ".."));
        var citadelDirectory = Path.Combine(gameRoot, "citadel");
        var gameInfoPath = Path.Combine(citadelDirectory, "gameinfo.gi");
        Directory.CreateDirectory(citadelDirectory);

        if (File.Exists(gameInfoPath) &&
            !HasUtf8Bom(gameInfoPath))
        {
            log.AppendLine($"Using existing resourcecompiler gameinfo.gi: {gameInfoPath}");
            return;
        }

        if (!string.IsNullOrWhiteSpace(gameRootPath) && !Directory.Exists(gameRootPath))
        {
            log.AppendLine($"WARNING: configured Deadlock Reduced CSDK root does not exist: {gameRootPath}");
        }

        File.WriteAllText(gameInfoPath, BuildMinimalGameInfo(addonName, gameRootPath), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        log.AppendLine($"Created minimal resourcecompiler gameinfo.gi: {gameInfoPath}");
    }

    private static string BuildMinimalGameInfo(string addonName, string? gameRootPath)
    {
        var mountedCitadel = GameInfoSearchPath(gameRootPath, "citadel");
        var mountedCore = GameInfoSearchPath(gameRootPath, "core");
        return $$"""
        "GameInfo"
        {
            game "citadel"
            title "Citadel"
            type multiplayer_only
            FileSystem
            {
                SearchPaths
                {
                    Mod citadel
                    Write citadel
                    Game citadel
                    Game citadel_addons/{{addonName}}
                    Game {{mountedCitadel}}
                    Game {{mountedCore}}
                    Mod core
                    Write core
                    Game core
                    AddonRoot citadel_addons
                }
            }
        }
        """;
    }

    private static string GameInfoSearchPath(string? gameRootPath, string folder)
    {
        if (string.IsNullOrWhiteSpace(gameRootPath))
        {
            return folder;
        }

        var path = Path.Combine(gameRootPath, folder).Replace('\\', '/');
        return $"\"{path}\"";
    }

    private static bool HasUtf8Bom(string path)
    {
        Span<byte> preamble = stackalloc byte[3];
        using var stream = File.OpenRead(path);
        return stream.Read(preamble) == 3 &&
               preamble[0] == 0xEF &&
               preamble[1] == 0xBB &&
               preamble[2] == 0xBF;
    }

    private static void WriteGeneratedFiles(string addonContentDirectory, IEnumerable<GeneratedModFile> files, StringBuilder log)
    {
        foreach (var file in files.Where(file => IsAddonSourcePath(file.Path)))
        {
            var relativePath = SafeRelativePath(file.Path);
            var targetPath = Path.GetFullPath(Path.Combine(addonContentDirectory, relativePath));
            var root = Path.GetFullPath(addonContentDirectory);
            if (!IsPathWithinRoot(targetPath, root))
            {
                throw new InvalidOperationException($"Unsafe generated file path: {file.Path}");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            File.WriteAllText(targetPath, file.Content, Encoding.UTF8);
            log.AppendLine($"Wrote content file: {targetPath}");
        }
    }

    private static bool IsAddonSourcePath(string path)
    {
        var normalized = path.Replace('\\', '/');
        return normalized.EndsWith(".vdata", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildPackToml(string addonGameDirectory, string outputPath) =>
        $"""
        [[step]]
        [step.pack]
        input_directory = {TomlString(addonGameDirectory)}
        output_path = {TomlString(outputPath)}
        exclude = ["cache_*.soc", "tools_thumbnail_cache.bin"]
        """;

    public void WriteGeneratedRoomFiles(string roomCode, IReadOnlyList<GeneratedModFile> files)
    {
        var config = GetEffectiveOptions();
        var roomDirectory = GeneratedRoomDirectory(config, SafeToken(roomCode));
        WriteGeneratedFiles(roomDirectory, files, new StringBuilder());
    }

    public void WriteGeneratedRoomArchive(string roomCode, string fileName, byte[] bytes)
    {
        var config = GetEffectiveOptions();
        var roomDirectory = GeneratedRoomDirectory(config, SafeToken(roomCode));
        Directory.CreateDirectory(roomDirectory);
        File.WriteAllBytes(Path.Combine(roomDirectory, SafeFileName(fileName)), bytes);
    }

    public int CleanupGeneratedCache(TimeSpan maxAge)
    {
        var config = GetEffectiveOptions();
        var cutoffUtc = DateTime.UtcNow - maxAge;
        var deleted = 0;
        var outputPath = Resolve(config.OutputVpkPath);
        var outputDirectory = Path.GetDirectoryName(outputPath) ?? environment.ContentRootPath;

        deleted += DeleteOldFiles(outputDirectory, "deadlock_ability_draft_*.vpk", cutoffUtc);
        deleted += DeleteOldFiles(outputDirectory, "deadpacker_*.toml", cutoffUtc);
        deleted += DeleteOldFiles(PackingLogDirectory(outputDirectory), "*.log", cutoffUtc);
        deleted += DeleteOldRoomDirectories(Path.Combine(outputDirectory, "Rooms"), cutoffUtc);
        deleted += DeleteOldRoomDirectories(Path.Combine(environment.ContentRootPath, "Data", "Packing", "Rooms"), cutoffUtc);
        return deleted;
    }

    public void DeleteRoomCache(string roomCode)
    {
        var config = GetEffectiveOptions();
        var safeRoomCode = SafeToken(roomCode);
        DeleteDirectoryIfExists(GeneratedRoomDirectory(config, safeRoomCode));
        DeleteDirectoryIfExists(PackingRoomDirectory(safeRoomCode));
    }

    private string Resolve(string path) =>
        Path.IsPathRooted(path) ? Path.GetFullPath(path) : Path.GetFullPath(Path.Combine(environment.ContentRootPath, path));

    private string GeneratedRoomDirectory(DeadPackerOptions config, string safeRoomCode)
    {
        var outputPath = Resolve(config.OutputVpkPath);
        var outputDirectory = Path.GetDirectoryName(outputPath) ?? environment.ContentRootPath;
        return Path.Combine(outputDirectory, "Rooms", safeRoomCode);
    }

    private string PackingRoomDirectory(string safeRoomCode) =>
        Path.Combine(environment.ContentRootPath, "Data", "Packing", "Rooms", safeRoomCode);

    private static void DeleteDirectoryIfExists(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        Directory.Delete(path, recursive: true);
    }

    private static int DeleteOldFiles(string directory, string pattern, DateTime cutoffUtc)
    {
        if (!Directory.Exists(directory))
        {
            return 0;
        }

        var deleted = 0;
        foreach (var path in Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly))
        {
            if (TryDeleteOldFile(path, cutoffUtc))
            {
                deleted++;
            }
        }

        return deleted;
    }

    private static int DeleteOldRoomDirectories(string directory, DateTime cutoffUtc)
    {
        if (!Directory.Exists(directory))
        {
            return 0;
        }

        var deleted = 0;
        foreach (var roomDirectory in Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly))
        {
            try
            {
                if (Directory.GetLastWriteTimeUtc(roomDirectory) > cutoffUtc)
                {
                    continue;
                }

                Directory.Delete(roomDirectory, recursive: true);
                deleted++;
            }
            catch
            {
            }
        }

        return deleted;
    }

    private static bool TryDeleteOldFile(string path, DateTime cutoffUtc)
    {
        try
        {
            if (File.GetLastWriteTimeUtc(path) > cutoffUtc)
            {
                return false;
            }

            File.Delete(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string PackingLogDirectory(string outputDirectory) => Path.Combine(outputDirectory, "packing_logs");

    private static string? LatestPackingLog(params string[] roots) =>
        RecentPackingLogs(roots).FirstOrDefault();

    private static IEnumerable<string> RecentPackingLogs(params string[] roots)
    {
        return roots
            .Where(Directory.Exists)
            .SelectMany(root => Directory.EnumerateFiles(root, "*.log", SearchOption.AllDirectories))
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .Take(8);
    }

    private static string SafeToken(string value)
    {
        var builder = new StringBuilder();
        foreach (var ch in value)
        {
            if (char.IsLetterOrDigit(ch) || ch is '_' or '-')
            {
                builder.Append(ch);
            }
        }

        return builder.Length == 0 ? "room" : builder.ToString();
    }

    private static string SafeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var builder = new StringBuilder();
        foreach (var ch in value)
        {
            builder.Append(invalid.Contains(ch) ? '_' : ch);
        }

        return builder.Length == 0 ? "download.zip" : builder.ToString();
    }

    private static string SafeRelativePath(string path)
    {
        var normalized = path.Replace('\\', '/').TrimStart('/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(segment => segment == ".."))
        {
            throw new InvalidOperationException($"Unsafe generated file path: {path}");
        }

        return normalized;
    }

    private static bool IsPathWithinRoot(string path, string root)
    {
        var fullPath = Path.GetFullPath(path);
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static string TomlString(string value) =>
        $"\"{value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}\"";

    private static string? ReadLogPreview(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        var text = File.ReadAllText(path, Encoding.UTF8);
        return text.Length <= 4000 ? text : text[^4000..];
    }
}

public static class DraftDisplayExtensions
{
    public static string TeamName(this DraftPlayerSlot slot) => slot.Team switch
    {
        DeadlockTeam.HiddenKing => "The Hidden King",
        DeadlockTeam.Archmother => "The Archmother",
        DeadlockTeam.Spectator => "Spectators",
        _ => "Unknown"
    };

    public static int TeamIndex(this DraftPlayerSlot slot) =>
        slot.TeamSlotIndex > 0
            ? slot.TeamSlotIndex
            : slot.Team == DeadlockTeam.HiddenKing ? slot.SlotNumber : slot.Team == DeadlockTeam.Archmother ? slot.SlotNumber - 6 : 0;
}

public sealed class DraftCacheCleanupService(
    DraftRoomService roomService,
    DeadPackerService deadPackerService,
    IOptions<CacheCleanupOptions> options,
    IOptions<GeneratedFilesOptions> generatedFilesOptions,
    ILogger<DraftCacheCleanupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (generatedFilesOptions.Value.CleanupOnStartup)
        {
            Cleanup();
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var config = options.Value;
            var interval = TimeSpan.FromMinutes(Math.Max(1, config.IntervalMinutes));
            try
            {
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (!config.Enabled)
            {
                continue;
            }

            Cleanup();
        }
    }

    private void Cleanup()
    {
        var maxAge = TimeSpan.FromHours(Math.Max(1, generatedFilesOptions.Value.RoomCacheLifetimeHours));
        try
        {
            var removedRooms = roomService.CleanupExpiredRooms(maxAge);
            var removedFiles = deadPackerService.CleanupGeneratedCache(maxAge);
            if (removedRooms > 0 || removedFiles > 0)
            {
                logger.LogInformation("Draft cache cleanup removed {RoomCount} rooms and {FileCount} files.", removedRooms, removedFiles);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Draft cache cleanup failed.");
        }
    }
}
