namespace SpireCompanion.Core;

/// <summary>Only observations on the guest's own side can settle a personal order.</summary>
public sealed record CoopChoiceReceipt(GameSnapshot Before, RoomOptionView Option)
{
    public string? Observe(GameSnapshot after)
    {
        if (Before.Room is not { } room || Before.Character != after.Character || after.MaxHp <= 0) return null;
        var name = GameText.Plain(Option.Name);
        if (room.Kind == "Reward" && Option.Id != "skip")
        {
            int Copies(GameSnapshot s) => s.Deck.Count(c => GameText.Plain(c.Name) == name);
            return Copies(after) > Copies(Before) ? $"「{name}」已加入我的牌组。" : null;
        }
        if (room.Kind == "Relic" && Option.Id != "skip")
        {
            int Copies(GameSnapshot s) => s.Relics.Count(c => GameText.Plain(c.Name) == name);
            return Copies(after) > Copies(Before) ? $"已获得遗物「{name}」。" : null;
        }
        if (room.Kind == "Rewards" && Option.Id != "proceed" && after.Gold > Before.Gold)
            return $"我的金币从 {Before.Gold} 增加到 {after.Gold}。";
        if (room.Kind == "Shop" && Option.Id is not ("open" or "close" or "proceed") && after.Gold < Before.Gold)
            return $"已提交「{name}」，我的金币从 {Before.Gold} 变为 {after.Gold}。";
        if (room.Kind == "Rest" && after.Hp > Before.Hp)
            return $"我的生命从 {Before.Hp} 恢复到 {after.Hp}。";
        // A transition by itself cannot prove a purchase or a specific item was received.
        if (after.Room is { } now && (now.Kind != room.Kind || now.Id != room.Id ||
            !room.Options.SequenceEqual(now.Options)) || after.Floor != Before.Floor || after.CanEndTurn)
            return $"已提交「{name}」，我的界面已更新。";
        return null;
    }
}
