#if GC2_MELEE
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using Arawn.GameCreator2.Networking.TestUtilities;
using GameCreator.Runtime.Characters;
using GameCreator.Runtime.Common;
using GameCreator.Runtime.Melee;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Arawn.GameCreator2.Networking.Melee.Tests
{
    public sealed class ParryCounterAuthorizationTests
    {
        private readonly List<Object> m_Objects = new();
        private NetworkMeleeManager m_Manager;
        private MeleeWeapon m_Weapon;
        private Skill m_Strike;
        private Skill m_Counter;

        [TearDown]
        public void TearDown()
        {
            if (m_Manager != null) EditModeLifecycle.Invoke(m_Manager, "OnDisable");
            for (int i = m_Objects.Count - 1; i >= 0; i--)
            {
                if (m_Objects[i] != null) Object.DestroyImmediate(m_Objects[i]);
            }
            m_Objects.Clear();
            NetworkMeleeManager.ClearRegistries();
        }

        [Test]
        public async Task DirectCounter_RequiresAndSpendsOnlyTheDefendersConfirmedParry()
        {
            Configure(isServer: true);
            NetworkMeleeController defender = CreateActor(41, isServer: true);
            NetworkMeleeController attacker = CreateActor(42, isServer: true);
            NetworkMeleeController bystander = CreateActor(43, isServer: true);
            await Equip(defender, m_Weapon);
            await Equip(bystander, m_Weapon);

            AssertRejected(defender, Counter(41, 42, 1), SkillRejectionReason.InvalidActionContext);
            Assert.That(Evaluate(defender, 42).Result, Is.EqualTo(NetworkBlockResult.None));
            AssertRejected(defender, Counter(41, 42, 2), SkillRejectionReason.InvalidActionContext);
            Parry(defender, 42);

            AssertRejected(bystander, Counter(43, 42, 1), SkillRejectionReason.InvalidActionContext);
            AssertRejected(defender, Counter(41, 43, 3), SkillRejectionReason.InvalidActionContext);
            AssertRejected(defender, Counter(43, 42, 4), SkillRejectionReason.InvalidActionContext);
            Character character = defender.GetComponent<Character>();
            character.Busy.SetBusy();
            AssertRejected(defender, Counter(41, 42, 5), SkillRejectionReason.CharacterBusy);
            character.Busy.SetAvailable();
            var flagged = Counter(41, 42, 6);
            flagged.ActionFlags = NetworkMeleeSkillActionFlags.FreeFlowCounter;
            AssertRejected(defender, flagged, SkillRejectionReason.InvalidActionContext);
            var badTime = Counter(41, 42, 7);
            badTime.ClientTimestamp = float.NaN;
            AssertRejected(defender, badTime, SkillRejectionReason.CheatSuspected);

            var stance = character.Combat.RequestStance<MeleeStance>();
            Assert.That(defender.ProcessSkillRequest(Counter(41, 42, 8), 41).Validated, Is.True);
            Assert.That(stance.Args.Target, Is.SameAs(attacker.gameObject));
            stance.ForceCancel();
            AssertRejected(defender, Counter(41, 42, 9), SkillRejectionReason.OnCooldown);
            // Do not let the normal rate limiter mask a missing one-use check.
            SetField(defender, "m_LastValidatedSkillRequestTime", float.NegativeInfinity);
            AssertRejected(defender, Counter(41, 42, 10), SkillRejectionReason.InvalidActionContext);
            var ordinary = Counter(41, 43, 11);
            ordinary.SkillHash = StableHashUtility.GetStableHash(m_Strike.name);
            Assert.That(defender.ProcessSkillRequest(ordinary, 41).Validated, Is.True,
                "An unrelated direct skill is not gated by the spent parry window.");
            stance.ForceCancel();
        }

        [TestCase("weapon swap")]
        [TestCase("registration replaced")]
        [TestCase("target replaced")]
        [TestCase("target pooled")]
        [TestCase("defender role reset")]
        [TestCase("expired")]
        public async Task DirectCounter_RejectsStaleParryContext(string invalidation)
        {
            MeleeWeapon alternate = Asset<MeleeWeapon>("Counter Alternate Weapon");
            Configure(isServer: true, alternate);
            NetworkMeleeController defender = CreateActor(51, isServer: true);
            NetworkMeleeController attacker = CreateActor(52, isServer: true);
            await Equip(defender, m_Weapon);
            Parry(defender, 52);
            var request = Counter(51, 52, 1);
            SkillRejectionReason expected = SkillRejectionReason.InvalidActionContext;

            switch (invalidation)
            {
                case "weapon swap":
                    await defender.GetComponent<Character>().Combat.Unequip(m_Weapon, new Args(defender.gameObject));
                    await Equip(defender, alternate);
                    request.WeaponHash = alternate.Id.Hash;
                    break;
                case "registration replaced":
                    MeleeWeapon sameId = Asset<MeleeWeapon>("Counter Same ID Weapon");
                    SetField(sameId, "m_Id", GetField(m_Weapon, "m_Id").GetValue(m_Weapon));
                    NetworkMeleeManager.RegisterMeleeWeapon(sameId);
                    expected = SkillRejectionReason.WeaponNotEquipped;
                    break;
                case "target replaced":
                    CreateActor(52, isServer: true);
                    break;
                case "target pooled":
                    EditModeLifecycle.Invoke(attacker, "OnDisable");
                    break;
                case "defender role reset":
                    defender.Initialize(false, false);
                    defender.Initialize(true, false);
                    break;
                case "expired":
                    FieldInfo windowField = GetField(defender, "m_ServerParryCounterWindow");
                    object window = windowField.GetValue(defender);
                    SetField(window, "ExpiresAt", Time.unscaledTimeAsDouble - 1d);
                    windowField.SetValue(defender, window);
                    break;
            }
            AssertRejected(defender, request, expected);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task PlayParryCounter_UsesSuppliedAttackerAtNativeEntry_WithoutChangingPrimary(bool host)
        {
            Configure(isServer: host, isClient: true);
            NetworkMeleeController defender = CreateActor(61, isServer: host, isLocal: true);
            NetworkMeleeController attacker = CreateActor(62, isServer: host);
            NetworkMeleeController bystander = CreateActor(63, isServer: host);
            await Equip(defender, m_Weapon);
            Character character = defender.GetComponent<Character>();
            MeleeStance stance = character.Combat.RequestStance<MeleeStance>();
            character.Combat.Targets.Primary = bystander.gameObject;
            var sent = new List<NetworkSkillRequest>();
            m_Manager.SendSkillRequestToServer = sent.Add;
            defender.PlayParryCounter(m_Weapon, m_Counter, null);
            Assert.That(sent, Is.Empty, "The dedicated call must not fall back to Primary.");
            if (host) Parry(defender, 62);

            // Real patched PlaySkill -> ToSkill -> AttackSkill.WhenEnter -> controller request.
            defender.PlayParryCounter(m_Weapon, m_Counter, attacker.gameObject);
            Assert.That(sent, Has.Count.EqualTo(1));
            Assert.That(sent[0].ActorNetworkId, Is.EqualTo(61u));
            Assert.That(sent[0].TargetNetworkId, Is.EqualTo(62u));
            Assert.That(sent[0].ComboNodeId, Is.EqualTo(ComboTree.NODE_INVALID));
            Assert.That(sent[0].SkillHash, Is.EqualTo(StableHashUtility.GetStableHash(m_Counter.name)));
            Assert.That(character.Combat.Targets.Primary, Is.SameAs(bystander.gameObject));
            if (host)
            {
                Assert.That(character.Busy.IsBusy, Is.True, "GC2 is already playing the local prediction.");
                AssertRejected(defender, Counter(61, 62, 100), SkillRejectionReason.CharacterBusy);
                Assert.That(defender.ProcessSkillRequest(sent[0], 61).Validated, Is.True,
                    "Normal host confirmation acknowledges the exact already-started operation.");
            }

            stance.ForceCancel();
            stance.PlaySkill(m_Weapon, m_Strike, attacker.gameObject);
            Assert.That(sent, Has.Count.EqualTo(2));
            Assert.That(sent[1].TargetNetworkId, Is.EqualTo(63u), "Ordinary direct play still uses Primary.");
            stance.ForceCancel();
        }

        private void Configure(bool isServer, MeleeWeapon alternate = null, bool isClient = false)
        {
            m_Weapon = Asset<MeleeWeapon>("Parry Authorization Weapon");
            SetField(m_Weapon, "m_Shield", Asset<QuietShield>("Parry Authorization Shield"));
            m_Strike = Asset<Skill>("Parry Authorization Incoming Strike");
            m_Counter = Asset<Skill>("Parry Authorization Off-combo Counter");
            NetworkMeleeManager.RegisterSkill(m_Strike);
            m_Manager = EditModeLifecycle.AddComponent<NetworkMeleeManager>(Track(new GameObject("Parry Manager")));
            var sets = new List<NetworkMeleeParryCounterSet>
            {
                new() { Weapon = m_Weapon, Skills = new[] { m_Counter } }
            };
            if (alternate != null) sets.Add(new() { Weapon = alternate, Skills = new[] { m_Counter } });
            SetField(m_Manager, "m_ParryCounters", sets.ToArray());
            m_Manager.Initialize(isServer, isClient);
            Assert.That(NetworkMeleeManager.Instance, Is.SameAs(m_Manager));
        }

        private NetworkMeleeController CreateActor(uint id, bool isServer, bool isLocal = false)
        {
            GameObject root = Track(new GameObject($"Parry Actor {id}"));
            EditModeLifecycle.AddComponent<Character>(root);
            NetworkCharacter identity = EditModeLifecycle.AddComponent<NetworkCharacter>(root);
            identity.SetManualNetworkId(id);
            NetworkMeleeController controller = EditModeLifecycle.AddComponent<NetworkMeleeController>(root);
            controller.Initialize(isServer, isLocal);
            m_Manager.RegisterController(id, controller);
            Assert.That(m_Manager.GetCharacterByNetworkId(id), Is.SameAs(identity));
            return controller;
        }

        private static async Task Equip(NetworkMeleeController controller, MeleeWeapon weapon)
        {
            await controller.GetComponent<Character>().Combat.Equip(weapon, null, new Args(controller.gameObject));
            controller.RegisterCurrentMeleeAssets();
        }

        private BlockEvaluationResult Evaluate(NetworkMeleeController defender, uint attacker) =>
            defender.EvaluateBlock(new NetworkMeleeHitRequest
            {
                ActorNetworkId = attacker,
                AttackerNetworkId = attacker,
                TargetNetworkId = defender.GetComponent<NetworkCharacter>().NetworkId,
                SkillHash = StableHashUtility.GetStableHash(m_Strike.name),
                StrikeDirection = Vector3.back
            }, 1f);

        private void Parry(NetworkMeleeController defender, uint attacker)
        {
            defender.GetComponent<Character>().Combat.Block.RaiseGuard();
            Assert.That(Evaluate(defender, attacker).Result, Is.EqualTo(NetworkBlockResult.Parried));
        }

        private NetworkSkillRequest Counter(uint actor, uint target, ushort id) => new()
        {
            ActorNetworkId = actor,
            TargetNetworkId = target,
            RequestId = id,
            CorrelationId = NetworkCorrelation.Compose(actor, id),
            SkillHash = StableHashUtility.GetStableHash(m_Counter.name),
            WeaponHash = m_Weapon.Id.Hash,
            ComboNodeId = ComboTree.NODE_INVALID,
            PreviousComboNodeId = ComboTree.NODE_INVALID
        };

        private static void AssertRejected(NetworkMeleeController controller, NetworkSkillRequest request, SkillRejectionReason reason)
        {
            NetworkSkillResponse response = controller.ProcessSkillRequest(request, request.ActorNetworkId);
            Assert.That(response.Validated, Is.False);
            Assert.That(response.RejectionReason, Is.EqualTo(reason));
        }

        private T Asset<T>(string name) where T : ScriptableObject
        {
            T asset = Track(ScriptableObject.CreateInstance<T>());
            asset.name = name;
            if (asset is MeleeWeapon weapon) SetField(weapon, "m_Id", new UniqueID(name));
            return asset;
        }

        private T Track<T>(T value) where T : Object
        {
            m_Objects.Add(value);
            return value;
        }

        private static FieldInfo GetField(object instance, string name)
        {
            for (Type type = instance.GetType(); type != null; type = type.BaseType)
            {
                FieldInfo field = type.GetField(name, BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (field != null) return field;
            }
            throw new MissingFieldException(instance.GetType().FullName, name);
        }

        private static void SetField(object target, string name, object value) => GetField(target, name).SetValue(target, value);

        private sealed class QuietShield : Shield
        {
            public override void OnRaise(Character character) { }
            public override void OnLower(Character character) { }
            public override void OnDefend(Args args, ShieldOutput shieldOutput, ReactionInput reaction) { }
        }
    }
}
#endif
