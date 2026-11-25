using FunGame.Core.Api;
using FunGame.Core.Entity;
using FunGame.Core.Library.Constant;

namespace OshimaBot.Gameplay;

/// <summary>
/// 存档还原后重建物品的**技能与特效**。
/// <para><c>EffectConverter.NewInstance()</c> 写死 <c>new Effect()</c>，技能特效类也没进 EffectFactory，
/// 反序列化只会得到基类特效：描述空、AddPassiveEffectToCharacter 返回空（装备无加成）。
/// 正解同旧版 <c>GetUser</c> 的 CharacterBuilder：用 <c>Skill.Copy()</c> 经技能工厂重建具体技能类，
/// 具体技能构造函数重新 new 出自己的特效实例（如「纯数值回复生命」），行为与描述一并恢复。</para>
/// <para>只用于魔法卡包：卡包的魔法/被动技能必须靠具体类才能生效；
/// 其它物品（武器/饰品/消耗品）保持快照技能，避免动摇模拟的确定性数值。</para>
/// </summary>
public static class ItemSkillRestorer
{
    /// <summary>重建整组技能；工厂造不出来的（动态/未知技能）保留原技能。</summary>
    public static SkillGroup Rebuild(SkillGroup source)
    {
        SkillGroup result = new();
        if (source.Active is not null) result.Active = RebuildOne(source.Active);
        result.Passives = [.. source.Passives.Select(RebuildOne)];
        result.Magics = [.. source.Magics.Select(RebuildOne)];
        return result;
    }

    /// <summary>
    /// 单个技能经工厂重建。具体类名/描述是派生展示值（如合成卡包的「火之矢 +7」），
    /// Copy 用 AllSkills 模板覆盖它们 —— 以存档快照为准恢复；级别也照快照。
    /// </summary>
    public static Skill RebuildOne(Skill skill)
    {
        // 先重建技能里的特效：JSON 物品（OpenItem/OpenSkill）的 Effects 由 SkillConverter
        // 还原成基类 Effect，OnEffectGained 空实现 —— 装备后被动属性完全不生效。
        RebuildEffects(skill);

        Skill concrete = skill.Copy();
        if (concrete.GetType() == typeof(Skill)) return skill;   // 工厂不认，保留原技能
        concrete.Name = skill.Name;
        concrete.Description = skill.Description;
        concrete.Level = skill.Level;
        return concrete;
    }

    /// <summary>把技能里的基类 Effect 经工厂重建为具体类（Effect.Copy 内部走 Factory.GetInstance）。</summary>
    private static void RebuildEffects(Skill skill)
    {
        if (skill.Effects.Count == 0) return;
        Effect[] baseEffects = [.. skill.Effects];
        skill.Effects.Clear();
        foreach (Effect effect in baseEffects)
        {
            Effect concrete = effect.Copy(skill);
            skill.Effects.Add(concrete.GetType() == typeof(Effect) ? effect : concrete);
        }
    }

    /// <summary>
    /// 重建角色自己的技能集合。装备卡包时 Core 的 OnItemEquip 会把卡包技能 Add 进 Character.Skills，
    /// 这些副本同样被 SkillConverter 还原成基类特效 —— 详情里「技能描述：」为空就是它们。
    /// HashSet 只读引用但元素可变，就地把旧实例换成具体类。
    /// </summary>
    public static void RestoreCharacterSkills(HashSet<Skill> skills)
    {
        if (skills.Count == 0) return;
        Skill[] rebuilt = [.. skills.Select(RebuildOne)];
        skills.Clear();
        foreach (Skill skill in rebuilt) skills.Add(skill);
    }

    /// <summary>
    /// 装备类物品（卡包/武器/防具/鞋子/饰品）就地为它重建技能与特效。
    /// JSON 物品（如 CalfSocks-圣诞限定）的被动特效是基类 Effect，不重建就完全没有属性加成。
    /// </summary>
    public static Item? RestoreFor(Item? item)
    {
        if (item is null) return null;
        ItemType type = item.ItemType;
        if (type is ItemType.MagicCardPack or ItemType.Weapon or ItemType.Armor
            or ItemType.Shoes or ItemType.Accessory)
            item.Skills = Rebuild(item.Skills);
        return item;
    }
}
