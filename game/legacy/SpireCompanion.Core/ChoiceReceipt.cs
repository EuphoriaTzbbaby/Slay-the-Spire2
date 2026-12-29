namespace SpireCompanion.Core;

/// <summary>Match changes on the same player's side. A clicked control is not proof of acquiring an item.</summary>
public sealed record ChoiceReceipt(GameSnapshot Before, RoomOptionView Option)
{
    public string? Observe(GameSnapshot after)
    {
        if (Before.Room is not { } room || Before.Character != after.Character || after.MaxHp <= 0) return null;
        var name = GameText.Plain(Option.Name);
        if (room.Kind == "Reward" && Option.Id != "skip")
        {
            int Copies(GameSnapshot s) => s.Deck.Count(c => GameText.Plain(c.Name) == name);
            return Copies(after) > Copies(Before) ? $"「{name}」已加入牌组。" : null;
        }
        if (room.Kind == "Relic" && Option.Id != "skip")
        {
            int Copies(GameSnapshot s) => s.Relics.Count(c => GameText.Plain(c.Name) == name);
            return Copies(after) > Copies(Before) ? $"已获得遗物「{name}」。" : null;
        }
        if (room.Kind == "Rewards" && name.StartsWith("金币 ", StringComparison.Ordinal) && after.Gold > Before.Gold)
            return $"金币从 {Before.Gold} 增加到 {after.Gold}。";
        if (room.Kind == "Shop" && Option.Id is not ("open" or "close" or "proceed") && after.Gold < Before.Gold)
            return $"已提交「{name}」，金币从 {Before.Gold} 变为 {after.Gold}。";
        if (room.Kind == "Rest" && after.Hp > Before.Hp)
            return $"生命从 {Before.Hp} 恢复到 {after.Hp}。";
        // A transition by itself cannot prove a purchase or a specific item was received.
        if (after.Room is { } now && (now.Kind != room.Kind || now.Id != room.Id ||
            !CurrentChoiceAdvice.Options(Before).SequenceEqual(CurrentChoiceAdvice.Options(after))) || after.Floor != Before.Floor || after.CanEndTurn)
            return $"已提交「{name}」，界面已更新。";
        return null;
    }
}
