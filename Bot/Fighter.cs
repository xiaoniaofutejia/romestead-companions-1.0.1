using System;
using System.Collections.Generic;
using CandideCreator.Shared.Serialization;
using CandideServer.MessageModels;

namespace RomesteadBot;

/// <summary>
/// 战斗：走 entity-deal-damage（客户端结算伤害后上报）。
///
/// 为什么不用 spells-cast-spell：
///   服务端 OnReceive_PlayerCastSpell 传 CastByPlayer = true，
///   而服务端所有攻击类法术的 DoCast 都是
///       if (!context.CastByPlayer) { ...创建弹幕... }
///   被门禁的类：AreaOfEffect / ConeAttack / Explosion / InstantSingleTarget /
///              LineAttack / LineGrappleHook / SingleProjectileAttack
///   即玩家施法时服务端【不创建任何弹幕】，所以 spells-cast-spell 对攻击无效。
///
/// 真实链路：客户端本地结算伤害 → 发 entity-deal-damage → 服务端 ApplyDamage + 广播。
///
/// 限制：DamageEntity 第一行是
///   ServerGameState.Entities.TryGetValue(VictimId, ...)  否则静默 return
/// 所以只能命中登记在该字典里的实体（玩家、部分存档实体），
/// 树木/多数敌人住在 BigSystem（chunk 实体），对它们无效。
/// </summary>
public class Fighter
{
    readonly BotClient _bot;
    readonly CandideReflection _refl;
    readonly CharacterController _ctrl;

    /// <summary>攻击者（自己）实体 Id</summary>
    public Guid OwnerEntityId { get; set; }

    public Fighter(BotClient bot, CandideReflection refl, CharacterController ctrl)
    {
        _bot = bot; _refl = refl; _ctrl = ctrl;
    }

    /// <summary>
    /// 对目标实体造成伤害（entity-deal-damage）。
    /// </summary>
    public bool Hit(Guid victimId, float damage, Microsoft.Xna.Framework.Vector3 hitPosition,
                    Guid? ownerId = null, string spellId = null)
    {
        GameData.EnsureLoaded();

        // HitInfo 是 struct，但 Damage/Resisted 是 class，
        // 必须显式 new，否则服务端 DamageSum() 会 NRE 导致整个主机崩溃。
        var hitInfo = new Shared.Combat.HitInfo
        {
            Critical = false,
            Damage = new Shared.Combat.DamageTypesArray(damage),
            Resisted = new Shared.Combat.DamageTypesArray(),
            Knockback = 0f,
            ResistedKnockbackPercentage = 0f,
            KnockbackDirection = Microsoft.Xna.Framework.Vector3.Zero,
            StunPower = 0f,
        };

        var msg = new DealDamageMessage
        {
            OwnerId = ownerId,
            VictimId = victimId,
            Damage = damage,
            BeforeHealth = 0f,
            NewHealth = 0f,
            DamageVfx = default,
            HitPosition = hitPosition,
            HitVelocity = Microsoft.Xna.Framework.Vector3.Zero,
            ShowDamageText = true,
            HitInfo = hitInfo,
            DamageSourceType = Shared.Combat.DamageSourceType.Impact,
            AttackType = Shared.Combat.AttackType.Melee,
            SpellId = spellId,
            DoNotShareDamage = false,
        };

        var bytes = MessageCodec.BuildEvent(_refl, "entity-deal-damage", msg);
        _bot.Send(bytes, LiteNetLib.DeliveryMethod.ReliableOrdered);
        _bot.Pump(150);
        Console.WriteLine($"[战斗] → entity-deal-damage {bytes.Length}B 目标={victimId.ToString()[..8]} 伤害={damage:F0}");
        return true;
    }
}
