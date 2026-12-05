#if GC2_MELEE
using System;
using System.Threading.Tasks;
using GameCreator.Runtime.Common;
using GameCreator.Runtime.VisualScripting;
using GameCreator.Runtime.Melee;
using UnityEngine;

namespace Arawn.GameCreator2.Networking.Melee
{
    [Serializable]
    [Title("Play Network Parry Counter")]
    [Description("Only the parrier's owning peer plays a configured counter against the attacker from a live, authority-only Network Action.")]
    [Category("Network/Melee/Play Parry Counter")]
    [Keywords("Shield", "Parry", "Counter", "Riposte", "Owner")]
    [Image(typeof(IconMeleeSkill), ColorTheme.Type.Green)]
    public sealed class InstructionNetworkPlayParryCounter : Instruction
    {
        protected override Task Run(Args args)
        {
            // GC2 Player refers to the process-local player. Use neither it nor the current
            // lock-on. The committed action identifies both participants on this replica.
            var context = NetworkActionContext.Current;
            if (!TryGetLocalParrier(in context, out var controller)) return DefaultResult;
            MeleeWeapon weapon = controller.CurrentMeleeWeapon;
            Skill skill = NetworkMeleeManager.Instance?.PickParryCounterSkill(weapon);
            if (skill != null) controller.PlayParryCounter(weapon, skill, context.Target);
            return DefaultResult;
        }

        internal static bool TryGetLocalParrier(in NetworkActionExecutionContext context,
            out NetworkMeleeController controller)
        {
            controller = null;
            if (context.Phase != NetworkActionContextPhase.Applied || context.IsSnapshot ||
                context.Broadcast.EffectKind != NetworkActionEffectKind.TransientEvent ||
                context.Actor == null || context.Target == null || context.ActorNetworkId == context.TargetNetworkId)
                return false;

            var actor = context.Actor.GetComponent<NetworkCharacter>();
            var endpoint = context.Target.GetComponent<NetworkActionEndpoint>();
            if (actor == null || !actor.IsLocalPlayer || actor.NetworkId == 0 || actor.NetworkId != context.ActorNetworkId ||
                endpoint == null || endpoint.NetworkId == 0 || endpoint.NetworkId != context.TargetNetworkId ||
                endpoint.EndpointHash != context.Broadcast.EndpointHash ||
                !endpoint.TryGetBinding(context.ActionHash, context.ActionId, context.Broadcast.SchemaVersion, out var binding, out _) ||
                binding.Definition.AuthorityPolicy != NetworkActionAuthorityPolicy.AuthorityOnly)
                return false;

            controller = actor.GetComponent<NetworkMeleeController>();
            return controller != null && controller.IsLocalClient;
        }
    }
}
#endif
