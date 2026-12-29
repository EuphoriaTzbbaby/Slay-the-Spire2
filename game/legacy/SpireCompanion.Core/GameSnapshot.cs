using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SpireCompanion.Core;

public sealed record CardView(int Index, string Id, string Name, string Cost, bool Upgraded, string Text = "");
public sealed record ItemView(int Index, string Id, string Name, string Text = "");
public sealed record EnemyView(int Index, string Id, string Name, int Hp, int MaxHp, int Block, string Intent = "");
public sealed record TeammateView(string Character, int Hp, int MaxHp, int Block, int? Energy, string[] Hand, bool EndedTurn);
public sealed record RoomOptionView(string Id, string Name, string Detail, bool Locked);
public sealed record RoomView(string Kind, string Title, string Description, RoomOptionView[] Options)
{
    /// <summary>Runtime identity of the screen that produced this room; stable for one visit.</summary>
    public string Id { get; init; } = "";

    /// <summary>How many cards a selection screen wants; 1 for ordinary single-pick screens.</summary>
    public int Required { get; init; } = 1;
}

public sealed record GameSnapshot(string Scene, string Character, int Hp, int MaxHp, int Gold,
    string[] Hand, string CombatTurn, bool CanEndTurn, string BlockReason, string Revision = "")
{
    public int? Energy { get; init; }
    public int Block { get; init; }
    public CardView[] Cards { get; init; } = [];
    public CardView[] Deck { get; init; } = [];
    public ItemView[] Relics { get; init; } = [];
    public ItemView[] Potions { get; init; } = [];
    public EnemyView[] Enemies { get; init; } = [];
    /// <summary>Event, shop, rest site and similar screens: the options the player can actually pick.</summary>
    public RoomView? Room { get; init; }

    /// <summary>Current run floor and ascension, used for tool queries and plan reviews.</summary>
    public int Floor { get; init; }
    public int Ascension { get; init; }
    /// <summary>Optional real-time recommendation and win-rate from SpireAdvisor/SpireNet when installed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AdvisorRecommendation? Advisor { get; init; }
    /// <summary>Teammate states in multiplayer co-op runs; null in solo runs.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TeammateView[]? Teammates { get; init; }
    [JsonIgnore]
    // Inference is asynchronous metadata. Only an actual change of game state invalidates a click or reply.
    public string Fingerprint => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(Advisor == null ? this : this with { Advisor = null })));
}

