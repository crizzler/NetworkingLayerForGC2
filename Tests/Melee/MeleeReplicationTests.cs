#if GC2_MELEE
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Arawn.GameCreator2.Networking.Combat;
using Arawn.GameCreator2.Networking.Melee.Transport.PurrNet;
using Arawn.GameCreator2.Networking.Security;
using Arawn.GameCreator2.Networking.TestUtilities;
using GameCreator.Runtime.Characters;
using GameCreator.Runtime.Common;
using GameCreator.Runtime.Melee;
using NUnit.Framework;
using PurrNet.Packing;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace Arawn.GameCreator2.Networking.Melee.Tests
{
    public sealed class MeleeReplicationTests
    {
        private readonly List<UnityEngine.Object> m_Cleanup = new();

        private sealed class TestReaction : Reaction
        {
        }

        private sealed class TestGuardShield : Shield
        {
            public int Raises { get; private set; }

            public override void OnRaise(Character character) => Raises++;
            public override void OnLower(Character character) { }
        }

        private sealed class RetargetReactionSpeed : GetDecimalConstantOne
        {
            public override double Get(Args args)
            {
                args.ChangeSelf(args.Target);
                args.ChangeTarget((GameObject)null);
                return 1;
            }
        }

        private sealed class TargetDependentPower : GetDecimalConstantOne
        {
            public GameObject Attacker;
            public GameObject Defender;

            public override double Get(Args args) =>
                args.Self == Attacker && args.Target == Defender ? 18 : 2;
        }

        [Test]
        [NUnit.Framework.Category("GC2Networking.MeleeHealth")]
        public void MeleeDamagePower_ReceivesTheAttackerAndStruckCharacter()
        {
            var attacker = Track(new GameObject("Attacker")).AddComponent<Character>();
            var defender = Track(new GameObject("Defender")).AddComponent<Character>();
            var skill = Track(ScriptableObject.CreateInstance<Skill>());
            SetPrivateField(skill, "m_Power", new PropertyGetDecimal(new TargetDependentPower
            {
                Attacker = attacker.gameObject,
                Defender = defender.gameObject
            }));
            var validator = new MeleeLagCompensationValidator(new MeleeValidationConfig());

            float damage = InvokePrivateResult<float>(validator, "GetBaseDamage", skill, attacker, defender);

            Assert.That(damage, Is.EqualTo(18f));
        }

        [TestCase(0f)]
        [TestCase(-5f)]
        [TestCase(float.NaN)]
        [TestCase(float.PositiveInfinity)]
        [NUnit.Framework.Category("GC2Networking.MeleeHealth")]
        public void AuthoredNonDamagingPower_DoesNotBecomeDefaultDamage(float power)
        {
            var attacker = Track(new GameObject("Attacker")).AddComponent<Character>();
            var defender = Track(new GameObject("Defender")).AddComponent<Character>();
            var skill = Track(ScriptableObject.CreateInstance<Skill>());
            SetPrivateField(skill, "m_Power", new PropertyGetDecimal(power));
            var validator = new MeleeLagCompensationValidator(new MeleeValidationConfig { DefaultBaseDamage = 10f });

            Assert.That(InvokePrivateResult<float>(validator, "GetBaseDamage", skill, attacker, defender), Is.Zero);
            Assert.That(InvokePrivateResult<float>(validator, "GetBaseDamage", (Skill)null, attacker, defender), Is.EqualTo(10f));
        }

        [TestCase(false, true, false, NetworkBlockResult.Parried, true)]
        [TestCase(false, true, false, NetworkBlockResult.Blocked, false)]
        [TestCase(false, false, false, NetworkBlockResult.Parried, false)]
        [TestCase(true, true, false, NetworkBlockResult.Parried, false)]
        [TestCase(false, true, true, NetworkBlockResult.Parried, false)]
        public void ConfirmedParry_ArmsStockRiposteConditionOnlyOnConnectedDefender(
            bool isServer, bool isLocal, bool deferred, NetworkBlockResult result, bool expected)
        {
            NetworkMeleeManager manager = CreateManager(isServer, true);
            NetworkMeleeController defender = CreateParticipant("Parrying defender", 42, isLocal);
            NetworkMeleeController attacker = CreateParticipant("Parried attacker", 41, false);

            var condition = new ConditionMeleeCompareTimeLastParry();
            var args = new Args(defender.gameObject, attacker.gameObject);
            Assert.That(condition.Check(args), Is.False);
            bool? eligibleInVisualScript = null;
            defender.OnHitConfirmed += _ => eligibleInVisualScript = condition.Check(args);
            if (!deferred) manager.RegisterController(42, defender);

            manager.ReceiveHitBroadcast(new NetworkMeleeHitBroadcast
            {
                AttackerNetworkId = 41,
                TargetNetworkId = 42,
                BlockResult = (byte)result
            });
            if (deferred) manager.RegisterController(42, defender);

            Assert.That(eligibleInVisualScript, Is.EqualTo(expected));
            Assert.That(condition.Check(args), Is.EqualTo(expected));
            Assert.That(condition.Check(new Args(attacker.gameObject, defender.gameObject)), Is.False);
            defender.GetComponent<Character>().Combat.ResetParryTime();
            Assert.That(condition.Check(args), Is.False);

            NetworkMeleeController CreateParticipant(string name, uint id, bool local)
            {
                GameObject root = Track(new GameObject(name));
                EditModeLifecycle.AddComponent<Character>(root);
                EditModeLifecycle.AddComponent<NetworkCharacter>(root).SetManualNetworkId(id);
                NetworkMeleeController controller = EditModeLifecycle.AddComponent<NetworkMeleeController>(root);
                controller.Initialize(isServer, local);
                if (id == 41) manager.RegisterController(id, controller);
                return controller;
            }
        }

        private sealed class TestFreeFlowReceiver : MonoBehaviour, INetworkFreeFlowCombatReceiver
        {
            public int ApplyCount;
            public bool Attackable;
            public bool Counterable;
            public bool AttackToken;
            public float ScoreBonus;
            public GameObject SelectedPlayer;

            public bool IsNetworkFreeFlowWeapon(MeleeWeapon weapon) => true;
            public void CollectNetworkSkills(
                MeleeWeapon weapon,
                System.Action<Skill, NetworkFreeFlowSkillUse> registerUse,
                System.Action<Skill> registerDirectPlay) { }
            public void GetNetworkSettings(
                MeleeWeapon weapon,
                out float attackRadius,
                out float scanRadius,
                out float counterRadius,
                out float counterCooldown,
                out bool requireAttackLineOfSight,
                out bool requireCounterLineOfSight,
                out int occlusionLayerMask)
            {
                attackRadius = 3f;
                scanRadius = 8f;
                counterRadius = 4f;
                counterCooldown = 0.5f;
                requireAttackLineOfSight = false;
                requireCounterLineOfSight = false;
                occlusionLayerMask = Physics.DefaultRaycastLayers;
            }
            public bool TryCaptureNetworkState(
                out bool isAttackable,
                out bool isCounterable,
                out bool hasAttackToken,
                out float scoreBonus)
            {
                isAttackable = Attackable;
                isCounterable = Counterable;
                hasAttackToken = AttackToken;
                scoreBonus = ScoreBonus;
                return true;
            }
            public void ApplyReplicatedNetworkState(
                bool isAttackable,
                bool isCounterable,
                bool hasAttackToken,
                float scoreBonus,
                GameObject selectedPlayer)
            {
                ApplyCount++;
                Attackable = isAttackable;
                Counterable = isCounterable;
                AttackToken = hasAttackToken;
                ScoreBonus = scoreBonus;
                SelectedPlayer = selectedPlayer;
            }
            public bool TryConsumeNetworkCounterWindow()
            {
                if (!Counterable) return false;
                Counterable = false;
                return true;
            }
            public Vector3 GetNetworkAimPoint() => transform.position;
            public void SetNetworkSelectedPlayer(GameObject selectedPlayer) =>
                SelectedPlayer = selectedPlayer;
            public void SetNetworkSimulation(
                bool runLocalPlayerRuntime,
                bool runAuthoritativeNpcSimulation) { }
        }

        private sealed class TestTransportBridge : NetworkTransportBridge
        {
            public override bool IsServer => true;
            public override bool IsClient => false;
            public override bool IsHost => false;
            public override float ServerTime => 1f;

            public override void SendToServer(uint characterNetworkId, NetworkInputState[] inputs)
            {
            }

            public override void SendToOwner(
                uint ownerClientId,
                uint characterNetworkId,
                NetworkPositionState state,
                float serverTime)
            {
            }

            public override void Broadcast(
                uint characterNetworkId,
                NetworkPositionState state,
                float serverTime,
                uint excludeClientId = uint.MaxValue,
                NetworkRecipientFilter relevanceFilter = null)
            {
            }
        }

        [SetUp]
        public void SetUp()
        {
            SetForcedDiagnostics(false);
            SecurityIntegration.ClearModuleServerContexts();
            NetworkMeleeManager.ClearRegistries();
        }

        [TearDown]
        public void TearDown()
        {
            for (int i = m_Cleanup.Count - 1; i >= 0; i--)
            {
                if (m_Cleanup[i] != null) UnityEngine.Object.DestroyImmediate(m_Cleanup[i]);
            }

            m_Cleanup.Clear();
            NetworkMeleeManager.ClearRegistries();
            SecurityIntegration.ClearModuleServerContexts();
            SetForcedDiagnostics(false);
        }

        [Test]
        public void PurrNetMeleeTransport_DefaultLogging_HasNoTemporaryHostOrClientPrefixes()
        {
            string fullPath = Path.Combine(
                Application.dataPath,
                "Arawn/NetworkingLayerForGC2/Runtime/Transport/PurrNet/Melee/PurrNetMeleeTransportBridge.cs");
            Assert.That(File.Exists(fullPath), Is.True, "Missing PurrNet Melee transport source");

            string source = File.ReadAllText(fullPath);
            StringAssert.DoesNotContain("[NetworkMeleeHostDebug]", source);
            StringAssert.DoesNotContain("[NetworkMeleeClientDebug]", source);
            StringAssert.DoesNotContain("NetworkMeleeHostTrace", source);
            StringAssert.DoesNotContain("HostTraceEnabled", source);
        }

        [Test]
        [NUnit.Framework.Category("GC2Networking.FreeFlow")]
        public void CharacterSnapshot_PurrNetRoundTrip_PreservesWeaponAndBlock()
        {
            var expected = new NetworkMeleeCharacterSnapshot
            {
                CharacterNetworkId = 73,
                HasWeaponState = true,
                WeaponState = new NetworkMeleeWeaponState
                {
                    WeaponHash = 991,
                    ShieldFlags = NetworkMeleeWeaponState.SHIELD_RAISED |
                                  NetworkMeleeWeaponState.SHIELD_PARRY_WINDOW,
                    BlockTiming = 128
                },
                HasBlockState = true,
                BlockState = new NetworkBlockBroadcast
                {
                    CharacterNetworkId = 73,
                    Action = NetworkBlockAction.Raise,
                    ServerTimestamp = 12.25f,
                    ShieldHash = 119
                },
                HasFreeFlowState = true,
                FreeFlowState = new NetworkFreeFlowCombatState
                {
                    CharacterNetworkId = 73,
                    StateVersion = 19,
                    TargetNetworkId = 74,
                    Flags = NetworkFreeFlowCombatState.AttackableFlag |
                            NetworkFreeFlowCombatState.CounterableFlag,
                    ScoreBonus = 2.75f
                }
            };

            NetworkMeleeCharacterSnapshot actual = RoundTrip(expected);

            Assert.That(actual.CharacterNetworkId, Is.EqualTo(73));
            Assert.That(actual.HasWeaponState, Is.True);
            Assert.That(actual.WeaponState.WeaponHash, Is.EqualTo(991));
            Assert.That(actual.WeaponState.ShieldFlags, Is.EqualTo(expected.WeaponState.ShieldFlags));
            Assert.That(actual.WeaponState.BlockTiming, Is.EqualTo(128));
            Assert.That(actual.HasBlockState, Is.True);
            Assert.That(actual.BlockState.Action, Is.EqualTo(NetworkBlockAction.Raise));
            Assert.That(actual.BlockState.ServerTimestamp, Is.EqualTo(12.25f));
            Assert.That(actual.HasFreeFlowState, Is.True);
            Assert.That(actual.FreeFlowState.StateVersion, Is.EqualTo(19));
            Assert.That(actual.FreeFlowState.TargetNetworkId, Is.EqualTo(74));
            Assert.That(actual.FreeFlowState.IsAttackable, Is.True);
            Assert.That(actual.FreeFlowState.IsCounterable, Is.True);
            Assert.That(actual.FreeFlowState.ScoreBonus, Is.EqualTo(2.75f));
        }

        [Test]
        public void ReactionBroadcast_PurrNetRoundTrip_PreservesSequenceAndVerticalDirection()
        {
            var expected = new NetworkReactionBroadcast
            {
                CharacterNetworkId = 17,
                FromNetworkId = 18,
                Sequence = 0xF1020304u,
                ReactionHash = 991,
                PlaybackKind = NetworkReactionPlaybackKind.DirectShield,
                Direction = NetworkReactionBroadcast.CompressDirection(Vector3.up),
                DirectionY = NetworkReactionBroadcast.CompressDirectionY(Vector3.up),
                Power = NetworkReactionBroadcast.CompressPower(4.5f)
            };

            NetworkReactionBroadcast actual = RoundTrip(expected);

            Assert.That(actual.CharacterNetworkId, Is.EqualTo(expected.CharacterNetworkId));
            Assert.That(actual.FromNetworkId, Is.EqualTo(expected.FromNetworkId));
            Assert.That(actual.Sequence, Is.EqualTo(expected.Sequence));
            Assert.That(actual.PlaybackKind, Is.EqualTo(expected.PlaybackKind));
            Assert.That(actual.ReactionHash, Is.EqualTo(expected.ReactionHash));
            Assert.That(actual.GetDirection().y, Is.GreaterThan(0.9f));
            Assert.That(actual.GetPower(), Is.EqualTo(expected.GetPower()).Within(0.001f));
        }

        [Test]
        public void ExplicitReactionRegistry_UsesStableAssetNameHash()
        {
            TestReaction reaction = Track(ScriptableObject.CreateInstance<TestReaction>());
            reaction.name = "Network Lift Reaction";

            NetworkMeleeManager.RegisterReaction(reaction);
            int hash = NetworkMeleeManager.GetReactionHash(reaction);

            Assert.That(hash, Is.EqualTo(StableHashUtility.GetStableHash(reaction.name)));
            Assert.That(NetworkMeleeManager.GetReactionByHash(hash), Is.SameAs(reaction));
        }

        [Test]
        public void ShieldParry_ReportsOriginalParticipantsAfterAuthoredReactionRetargetsArgs()
        {
            GameObject attacker = Track(new GameObject("Parried attacker"));
            GameObject defender = Track(new GameObject("Parrying defender"));
            EditModeLifecycle.AddComponent<Character>(defender);
            TestReaction reaction = Track(ScriptableObject.CreateInstance<TestReaction>());
            typeof(Reaction).GetField("m_ReactionList", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(reaction, new ReactionList(new ReactionItem()));
            typeof(Reaction).GetField("m_Speed", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(reaction, new PropertyGetDecimal(new RetargetReactionSpeed()));
            var response = new ShieldResponseParry();
            typeof(TShieldResponse).GetField("m_Reaction", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(response, reaction);

            FieldInfo callbackField = typeof(TShieldResponse).GetField("NetworkReactionResolved");
            Assert.That(callbackField, Is.Not.Null, "Apply the current Melee authority patch.");
            object previous = callbackField.GetValue(null);
            Args publishedArgs = null;
            System.Action<TShieldResponse, Args, ShieldOutput, ReactionInput, Reaction, ReactionOutput>
                capture = (_, args, _, _, _, _) => publishedArgs = args;
            var authoredArgs = new Args(defender, attacker);

            try
            {
                callbackField.SetValue(null, capture);
                response.Run(
                    authoredArgs,
                    new ShieldOutput(true, Vector3.zero, 0f, BlockType.Parry),
                    new ReactionInput(Vector3.back, 1f));
            }
            finally
            {
                callbackField.SetValue(null, previous);
            }

            Assert.That(authoredArgs.Self, Is.SameAs(attacker), "The authored property must actually retarget the context.");
            Assert.That(publishedArgs, Is.Not.Null);
            Assert.That(publishedArgs.Self, Is.SameAs(defender));
            Assert.That(publishedArgs.Target, Is.SameAs(attacker));
        }

        [Test]
        public void ReactionBroadcast_PurrNetRoundTrip_PreservesAuthoredNoneDirection()
        {
            var expected = new NetworkReactionBroadcast
            {
                CharacterNetworkId = 27,
                FromNetworkId = 28,
                Sequence = 9,
                Direction = NetworkReactionBroadcast.CompressDirection(Vector3.zero),
                DirectionY = NetworkReactionBroadcast.CompressDirectionY(Vector3.zero),
                Power = NetworkReactionBroadcast.CompressPower(2f)
            };

            NetworkReactionBroadcast actual = RoundTrip(expected);

            Assert.That(actual.Direction, Is.Zero);
            Assert.That(actual.DirectionY, Is.Zero);
            Assert.That(actual.GetDirection(), Is.EqualTo(Vector3.zero));
        }

        [Test]
        public void HitRequest_PurrNetRoundTrip_PreservesAttackTokenAndFullWidthComboId()
        {
            const int fullWidthComboId = unchecked((int)0x89ABCDEF);
            var expected = new NetworkMeleeHitRequest
            {
                RequestId = 31,
                ActorNetworkId = 41,
                CorrelationId = 0x71020304u,
                AttackCorrelationId = 0xF1020304u,
                ClientTimestamp = 12.5f,
                AttackerNetworkId = 41,
                TargetNetworkId = 42,
                HitPoint = new Vector3(1.25f, 2.5f, -3.75f),
                StrikeDirection = Vector3.up,
                SkillHash = -1352291518,
                WeaponHash = -1897370267,
                ComboNodeId = fullWidthComboId,
                AttackPhase = (byte)MeleePhase.Strike
            };

            NetworkMeleeHitRequest actual = RoundTrip(expected);

            Assert.That(actual.RequestId, Is.EqualTo(expected.RequestId));
            Assert.That(actual.ActorNetworkId, Is.EqualTo(expected.ActorNetworkId));
            Assert.That(actual.CorrelationId, Is.EqualTo(expected.CorrelationId));
            Assert.That(actual.AttackCorrelationId, Is.EqualTo(expected.AttackCorrelationId));
            Assert.That(actual.AttackerNetworkId, Is.EqualTo(expected.AttackerNetworkId));
            Assert.That(actual.TargetNetworkId, Is.EqualTo(expected.TargetNetworkId));
            Assert.That(actual.SkillHash, Is.EqualTo(expected.SkillHash));
            Assert.That(actual.WeaponHash, Is.EqualTo(expected.WeaponHash));
            Assert.That(actual.ComboNodeId, Is.EqualTo(fullWidthComboId));
            Assert.That(actual.AttackPhase, Is.EqualTo(expected.AttackPhase));
        }

        [Test]
        [NUnit.Framework.Category("GC2Networking.FreeFlow")]
        public void SkillPackets_PurrNetRoundTrip_PreserveFullWidthComboIds()
        {
            var expectedRequest = new NetworkSkillRequest
            {
                RequestId = 51,
                ActorNetworkId = 61,
                CorrelationId = 0x61020304u,
                TargetNetworkId = 62,
                SkillHash = 701,
                WeaponHash = 702,
                ComboNodeId = 0x1234ABCD,
                PreviousComboNodeId = unchecked((int)0x89ABCDEF),
                ClientTimestamp = 21.75f,
                InputKey = 3,
                IsChargeRelease = true,
                ChargeDuration = 1.25f,
                ActionFlags = NetworkMeleeSkillActionFlags.FreeFlowCounter,
                ActionStateRevision = 0xF1020304u
            };
            var expectedResponse = new NetworkSkillResponse
            {
                RequestId = 51,
                ActorNetworkId = 61,
                CorrelationId = 0x61020304u,
                Validated = true,
                RejectionReason = SkillRejectionReason.None,
                ComboNodeId = -123456789
            };
            var expectedBroadcast = new NetworkSkillBroadcast
            {
                CharacterNetworkId = 61,
                TargetNetworkId = 62,
                SkillHash = 701,
                WeaponHash = 702,
                ComboNodeId = int.MaxValue - 7,
                ServerTimestamp = 22.5f,
                IsCharged = true,
                ChargeLevel = 201
            };

            NetworkSkillRequest actualRequest = RoundTrip(expectedRequest);
            NetworkSkillResponse actualResponse = RoundTrip(expectedResponse);
            NetworkSkillBroadcast actualBroadcast = RoundTrip(expectedBroadcast);

            Assert.That(actualRequest.ComboNodeId, Is.EqualTo(expectedRequest.ComboNodeId));
            Assert.That(actualRequest.PreviousComboNodeId, Is.EqualTo(expectedRequest.PreviousComboNodeId));
            Assert.That(actualRequest.ClientTimestamp, Is.EqualTo(expectedRequest.ClientTimestamp));
            Assert.That(actualRequest.ActionFlags, Is.EqualTo(expectedRequest.ActionFlags));
            Assert.That(actualRequest.ActionStateRevision, Is.EqualTo(expectedRequest.ActionStateRevision));
            Assert.That(actualResponse.ComboNodeId, Is.EqualTo(expectedResponse.ComboNodeId));
            Assert.That(actualBroadcast.ComboNodeId, Is.EqualTo(expectedBroadcast.ComboNodeId));
        }

        [Test]
        public void OpaqueComboStates_AcceptFullWidthIdentifiers()
        {
            const int fullWidthComboId = unchecked((int)0x89ABCDEF);
            var attackState = new NetworkAttackState { ComboNodeId = fullWidthComboId };
            var chargeState = new NetworkChargeState { ChargeComboNodeId = fullWidthComboId };

            Assert.That(attackState.ComboNodeId, Is.EqualTo(fullWidthComboId));
            Assert.That(chargeState.ChargeComboNodeId, Is.EqualTo(fullWidthComboId));
        }

        [Test]
        public void ReactionSequence_DropsDuplicateButAllowsASecondValidatedHit()
        {
            NetworkMeleeController controller = CreateController("Melee Reaction Sequence");
            var first = new NetworkReactionBroadcast
            {
                CharacterNetworkId = 20,
                FromNetworkId = 21,
                Sequence = 7,
                ReactionHash = 22
            };

            Assert.That(
                InvokePrivateResult<bool>(controller, "ShouldSkipReactionBroadcastPlayback", first),
                Is.False);
            InvokePrivate(controller, "RememberReactionBroadcast", first);
            Assert.That(
                InvokePrivateResult<bool>(controller, "ShouldSkipReactionBroadcastPlayback", first),
                Is.True);

            NetworkReactionBroadcast replacement = first;
            replacement.Sequence = 8;
            Assert.That(
                InvokePrivateResult<bool>(controller, "ShouldSkipReactionBroadcastPlayback", replacement),
                Is.False,
                "An active reaction cannot suppress a distinct server-authorized strike.");
        }

        [Test]
        public void PendingSnapshot_LatestFullReplacementClearsOlderBlockState()
        {
            NetworkMeleeManager manager = CreateManager(false, true);

            manager.ReceiveCharacterSnapshot(new NetworkMeleeCharacterSnapshot
            {
                CharacterNetworkId = 44,
                HasWeaponState = true,
                WeaponState = new NetworkMeleeWeaponState { WeaponHash = 100 },
                HasBlockState = true,
                BlockState = new NetworkBlockBroadcast
                {
                    CharacterNetworkId = 44,
                    Action = NetworkBlockAction.Raise
                }
            });

            NetworkMeleeCharacterSnapshot replacement = NetworkMeleeCharacterSnapshot.Create(44);
            replacement.HasWeaponState = true;
            replacement.WeaponState = new NetworkMeleeWeaponState { WeaponHash = 200 };
            manager.ReceiveCharacterSnapshot(replacement);

            IDictionary pending = GetPrivateField<IDictionary>(manager, "m_PendingCharacterStates");
            Assert.That(pending.Count, Is.EqualTo(1));
            var actual = (NetworkMeleeCharacterSnapshot)pending[44u];
            Assert.That(actual.HasWeaponState, Is.True);
            Assert.That(actual.WeaponState.WeaponHash, Is.EqualTo(200));
            Assert.That(actual.HasBlockState, Is.True);
            Assert.That(actual.BlockState.Action, Is.EqualTo(NetworkBlockAction.Lower));
        }

        [TestCase(false)]
        [TestCase(true)]
        [NUnit.Framework.Category("GC2Networking.FreeFlow")]
        public void RemoteGuard_WaitsForMatchingShieldAndHonorsRelease(bool releaseBeforeEquip)
        {
            GameObject actor = Track(new GameObject("Melee Guard Replica"));
            Character character = EditModeLifecycle.AddComponent<Character>(actor);
            NetworkCharacter networkCharacter = EditModeLifecycle.AddComponent<NetworkCharacter>(actor);
            networkCharacter.SetManualNetworkId(44);
            NetworkMeleeController controller = EditModeLifecycle.AddComponent<NetworkMeleeController>(actor);
            controller.Initialize(isServer: false, isLocalClient: false);
            Block block = character.Combat.Block;
            TestGuardShield shield = Track(ScriptableObject.CreateInstance<TestGuardShield>());
            shield.name = "Expected Guard Shield";
            TestGuardShield otherShield = Track(ScriptableObject.CreateInstance<TestGuardShield>());
            otherShield.name = "Different Guard Shield";
            var broadcast = new NetworkBlockBroadcast
            {
                CharacterNetworkId = networkCharacter.NetworkId,
                Action = NetworkBlockAction.Raise,
                ShieldHash = StableHashUtility.GetStableHash(shield.Name)
            };

            controller.ReceiveBlockBroadcast(broadcast);
            Assert.That(block.IsBlocking, Is.False, "A raise with no shield would consume the guard transition.");

            block.SetShield(otherShield);
            InvokePrivate(controller, "Update");
            Assert.That(otherShield.Raises, Is.Zero);

            if (releaseBeforeEquip)
            {
                broadcast.Action = NetworkBlockAction.Lower;
                controller.ReceiveBlockBroadcast(broadcast);
            }

            block.SetShield(shield);
            character.Busy.MakeLegsBusy();
            InvokePrivate(controller, "Update");
            Assert.That(shield.Raises, Is.Zero);

            character.Busy.RemoveLegsBusy();
            InvokePrivate(controller, "Update");
            InvokePrivate(controller, "Update");
            Assert.That(block.IsBlocking, Is.EqualTo(!releaseBeforeEquip));
            Assert.That(shield.Raises, Is.EqualTo(releaseBeforeEquip ? 0 : 1));
        }

        [Test]
        [NUnit.Framework.Category("GC2Networking.FreeFlow")]
        public void FreeFlowState_PurrNetRoundTrip_PreservesRevisionFlagsAndScore()
        {
            var expected = new NetworkFreeFlowCombatState
            {
                CharacterNetworkId = 501,
                StateVersion = uint.MaxValue - 4,
                TargetNetworkId = 502,
                Flags = NetworkFreeFlowCombatState.AttackableFlag |
                        NetworkFreeFlowCombatState.AttackTokenFlag,
                ScoreBonus = 6.5f
            };

            NetworkFreeFlowCombatState actual = RoundTrip(expected);
            Assert.That(actual.CharacterNetworkId, Is.EqualTo(expected.CharacterNetworkId));
            Assert.That(actual.StateVersion, Is.EqualTo(expected.StateVersion));
            Assert.That(actual.TargetNetworkId, Is.EqualTo(expected.TargetNetworkId));
            Assert.That(actual.Flags, Is.EqualTo(expected.Flags));
            Assert.That(actual.ScoreBonus, Is.EqualTo(expected.ScoreBonus));
        }

        [Test]
        [NUnit.Framework.Category("GC2Networking.FreeFlow")]
        public void FreeFlowState_PendingBeforeAdapter_AppliesLatestRevisionOnceReady()
        {
            NetworkMeleeManager manager = CreateManager(false, true);
            manager.ReceiveFreeFlowState(new NetworkFreeFlowCombatState
            {
                CharacterNetworkId = 503,
                StateVersion = 7,
                Flags = NetworkFreeFlowCombatState.AttackableFlag |
                        NetworkFreeFlowCombatState.CounterableFlag,
                ScoreBonus = 3.25f
            });

            GameObject actor = Track(new GameObject("Late Free Flow NPC"));
            EditModeLifecycle.AddComponent<Character>(actor);
            NetworkCharacter networkCharacter =
                EditModeLifecycle.AddComponent<NetworkCharacter>(actor);
            networkCharacter.SetManualNetworkId(503);
            NetworkMeleeController controller =
                EditModeLifecycle.AddComponent<NetworkMeleeController>(actor);
            controller.Initialize(false, false);
            TestFreeFlowReceiver receiver = actor.AddComponent<TestFreeFlowReceiver>();
            NetworkFreeFlowCombatAdapter adapter =
                EditModeLifecycle.AddComponent<NetworkFreeFlowCombatAdapter>(actor);

            manager.RegisterController(503, controller);
            manager.RegisterFreeFlowAdapter(503, adapter);

            Assert.That(receiver.ApplyCount, Is.GreaterThanOrEqualTo(1));
            Assert.That(receiver.Attackable, Is.True);
            Assert.That(receiver.Counterable, Is.False,
                "A global counterable flag without an assigned authenticated local player must " +
                "not expose the counter prompt on this observer.");
            Assert.That(adapter.CurrentState.IsCounterable, Is.True,
                "The transport-neutral state still retains the authority counter window.");
            Assert.That(receiver.ScoreBonus, Is.EqualTo(3.25f));
            Assert.That(adapter.CurrentState.StateVersion, Is.EqualTo(7));
            Assert.That(
                GetPrivateField<IDictionary>(manager, "m_PendingCharacterStates").Contains(503u),
                Is.False);

            int applied = receiver.ApplyCount;
            manager.ReceiveFreeFlowState(new NetworkFreeFlowCombatState
            {
                CharacterNetworkId = 503,
                StateVersion = 6,
                Flags = 0,
                ScoreBonus = -10f
            });
            Assert.That(adapter.CurrentState.StateVersion, Is.EqualTo(7));
            Assert.That(receiver.ApplyCount, Is.EqualTo(applied),
                "A stale revision must be ignored without entering the pending cache.");
        }

        [Test]
        [NUnit.Framework.Category("GC2Networking.FreeFlow")]
        public void FreeFlowState_FullSnapshotOmissionClearsPriorState_ButLiveZeroDoesNot()
        {
            NetworkMeleeManager manager = CreateManager(false, true);

            GameObject selectedPlayer = Track(new GameObject("Selected Free Flow Player"));
            EditModeLifecycle.AddComponent<Character>(selectedPlayer);
            NetworkCharacter selectedNetworkCharacter =
                EditModeLifecycle.AddComponent<NetworkCharacter>(selectedPlayer);
            SetPrivateField(
                selectedNetworkCharacter,
                "m_ActorType",
                NetworkCharacterActorType.PlayerOwned);
            selectedNetworkCharacter.SetManualNetworkId(504);
            // This test only needs an authenticated local identity for assignment filtering.
            // Running full role initialization in EditMode replaces GC2's default driver, whose
            // disposal calls Object.Destroy and produces an expected-in-PlayMode error log.
            SetPrivateField(selectedNetworkCharacter, "m_RuntimeIsOwner", true);
            SetPrivateField(
                selectedNetworkCharacter,
                "m_RuntimeHasAuthenticatedPlayerOwner",
                true);
            NetworkMeleeController selectedController =
                EditModeLifecycle.AddComponent<NetworkMeleeController>(selectedPlayer);
            selectedController.Initialize(false, false);
            manager.RegisterController(504, selectedController);

            GameObject actor = Track(new GameObject("Free Flow Snapshot NPC"));
            EditModeLifecycle.AddComponent<Character>(actor);
            NetworkCharacter networkCharacter =
                EditModeLifecycle.AddComponent<NetworkCharacter>(actor);
            networkCharacter.SetManualNetworkId(503);
            NetworkMeleeController controller =
                EditModeLifecycle.AddComponent<NetworkMeleeController>(actor);
            controller.Initialize(false, false);
            TestFreeFlowReceiver receiver = actor.AddComponent<TestFreeFlowReceiver>();
            NetworkFreeFlowCombatAdapter adapter =
                EditModeLifecycle.AddComponent<NetworkFreeFlowCombatAdapter>(actor);
            manager.RegisterController(503, controller);
            manager.RegisterFreeFlowAdapter(503, adapter);

            manager.ReceiveFreeFlowState(new NetworkFreeFlowCombatState
            {
                CharacterNetworkId = 503,
                StateVersion = 7,
                TargetNetworkId = 504,
                Flags = NetworkFreeFlowCombatState.AttackableFlag |
                        NetworkFreeFlowCombatState.CounterableFlag |
                        NetworkFreeFlowCombatState.AttackTokenFlag,
                ScoreBonus = 4.5f
            });

            Assert.That(adapter.CurrentState.StateVersion, Is.EqualTo(7));
            Assert.That(receiver.Attackable, Is.True);
            Assert.That(receiver.Counterable, Is.True);
            Assert.That(receiver.AttackToken, Is.True);
            Assert.That(receiver.ScoreBonus, Is.EqualTo(4.5f));
            Assert.That(receiver.SelectedPlayer, Is.SameAs(selectedPlayer));

            int appliedBeforeLiveZero = receiver.ApplyCount;
            NetworkFreeFlowCombatState liveZero = NetworkFreeFlowCombatState.Create(503);
            liveZero.Flags = NetworkFreeFlowCombatState.AttackableFlag;
            liveZero.ScoreBonus = 99f;
            manager.ReceiveFreeFlowState(liveZero);

            Assert.That(adapter.CurrentState.StateVersion, Is.EqualTo(7));
            Assert.That(receiver.ApplyCount, Is.EqualTo(appliedBeforeLiveZero),
                "A live version-zero packet must not be interpreted as a clear tombstone.");

            manager.ReceiveCharacterSnapshot(NetworkMeleeCharacterSnapshot.Create(503));

            Assert.That(adapter.CurrentState.StateVersion, Is.Zero);
            Assert.That(adapter.CurrentState.TargetNetworkId, Is.Zero);
            Assert.That(adapter.CurrentState.Flags, Is.Zero);
            Assert.That(adapter.CurrentState.ScoreBonus, Is.Zero);
            Assert.That(receiver.Attackable, Is.False);
            Assert.That(receiver.Counterable, Is.False);
            Assert.That(receiver.AttackToken, Is.False);
            Assert.That(receiver.ScoreBonus, Is.Zero);
            Assert.That(receiver.SelectedPlayer, Is.Null);
        }

        [Test]
        [NUnit.Framework.Category("GC2Networking.FreeFlow")]
        public void FreeFlowStateVersion_WrapsWithoutAcceptingStaleRevisions()
        {
            Assert.That(NetworkFreeFlowStateVersion.Next(uint.MaxValue), Is.EqualTo(1u));
            Assert.That(NetworkFreeFlowStateVersion.IsNewer(1u, uint.MaxValue), Is.True);
            Assert.That(NetworkFreeFlowStateVersion.IsNewer(uint.MaxValue, 1u), Is.False);
            Assert.That(NetworkFreeFlowStateVersion.IsNewer(9u, 9u), Is.False);
        }

        [Test]
        public void CharacterSnapshot_CaptureDistinguishesUnknownRemoteEquipmentFromConfirmedUnequip()
        {
            const uint actorId = 45;
            NetworkMeleeManager manager = CreateManager(true, false);
            var bridge = EditModeLifecycle.AddComponent<TestTransportBridge>(Track(new GameObject("Melee Owner Bridge")));
            NetworkMeleeController controller = CreateSnapshotController(actorId, isServer: true);
            NetworkCharacter identity = controller.GetComponent<NetworkCharacter>();
            // Supply the role facts normally set by admission without swapping the GC2 driver.
            SetPrivateField(identity, "m_RuntimeIsServer", true);
            SetPrivateField(identity, "m_RuntimeHasAuthenticatedPlayerOwner", true);
            bridge.RegisterCharacter(identity);
            bridge.SetCharacterOwner(actorId, 7);
            manager.RegisterController(actorId, controller);
            Assert.That(bridge.TryVerifyActorOwnership(7, actorId, out _), Is.True);
            Assert.That(controller.IsServer && !controller.IsLocalClient, Is.True);

            NetworkMeleeCharacterSnapshot startup = manager.CaptureCharacterSnapshots()[0];
            Assert.That(startup.CharacterNetworkId, Is.EqualTo(actorId));
            Assert.That(startup.HasBlockState, Is.True);
            Assert.That(startup.HasWeaponState, Is.False,
                "A remote owner's unpublished equipment is unknown, not a confirmed unequip.");

            // A role change can leave a native weapon on the authority's replica. This is
            // still not a weapon update accepted from the authenticated owner.
            MeleeWeapon replicaWeapon = CreateComboWeapon(out _, out _);
            controller.ApplyRemoteWeaponState(
                new NetworkMeleeWeaponState { WeaponHash = replicaWeapon.Id.Hash }, replicaWeapon);
            Assert.That(controller.CurrentWeaponState.WeaponHash, Is.EqualTo(replicaWeapon.Id.Hash));
            Assert.That(manager.CaptureCharacterSnapshots()[0].HasWeaponState, Is.False);

            var accepted = new NetworkMeleeWeaponState { WeaponHash = replicaWeapon.Id.Hash };
            manager.RecordAuthoritativeWeaponState(actorId, accepted);
            NetworkMeleeCharacterSnapshot equipped = manager.CaptureCharacterSnapshots()[0];
            Assert.That(equipped.HasWeaponState, Is.True);
            Assert.That(equipped.WeaponState.WeaponHash, Is.EqualTo(accepted.WeaponHash));

            manager.RecordAuthoritativeWeaponState(actorId, NetworkMeleeWeaponState.None);
            NetworkMeleeCharacterSnapshot unequipped = manager.CaptureCharacterSnapshots()[0];
            Assert.That(unequipped.HasWeaponState, Is.True);
            Assert.That(unequipped.WeaponState.WeaponHash, Is.Zero);
        }

        [TestCase(false, TestName = "CharacterSnapshot_CapturesServerOwnedNpcEquipmentBeforePublication")]
        [TestCase(true, TestName = "CharacterSnapshot_CapturesHostLocalEquipmentBeforePublication")]
        public async System.Threading.Tasks.Task CharacterSnapshot_CapturesLocallyAuthoritativeEquipment(bool localOwner)
        {
            const uint actorId = 45;
            NetworkMeleeManager manager = CreateManager(true, localOwner);
            var bridge = EditModeLifecycle.AddComponent<TestTransportBridge>(Track(new GameObject("Melee Authority Bridge")));
            Assert.That(NetworkTransportBridge.Active, Is.SameAs(bridge));
            NetworkMeleeController controller = CreateSnapshotController(actorId, isServer: true);
            NetworkCharacter identity = controller.GetComponent<NetworkCharacter>();
            if (!localOwner)
            {
                SetPrivateField(identity, "m_ActorType", NetworkCharacterActorType.NPC);
                identity.InitializeNetworkRole(
                    isServer: true, isOwner: false, isHost: false, hasAuthenticatedPlayerOwner: false);
                Assert.That(identity.IsServerAuthoritativeNPC && identity.HasSimulationAuthority, Is.True);
            }
            controller.Initialize(isServer: true, isLocalClient: localOwner);
            bridge.RegisterCharacter(identity);
            manager.RegisterController(actorId, controller);

            // Capture a known empty state, then equip without waiting for the next publication.
            NetworkMeleeCharacterSnapshot empty = manager.CaptureCharacterSnapshots()[0];
            Assert.That(empty.HasWeaponState, Is.True);
            Assert.That(empty.WeaponState.WeaponHash, Is.Zero);
            MeleeWeapon weapon = CreateComboWeapon(out _, out _);
            Character character = controller.GetComponent<Character>();
            await character.Combat.Equip(weapon, null, new Args(character.gameObject));
            Assert.That(character.Combat.IsEquipped(weapon), Is.True);

            NetworkMeleeCharacterSnapshot equipped = manager.CaptureCharacterSnapshots()[0];
            Assert.That(equipped.HasWeaponState, Is.True);
            Assert.That(equipped.WeaponState.WeaponHash, Is.EqualTo(weapon.Id.Hash));
        }

        [TestCase(false, TestName = "CharacterSnapshot_OmittedWeaponPreservesEquippedReplica")]
        [TestCase(true, TestName = "CharacterSnapshot_ConfirmedUnequipClearsEquippedReplica")]
        public void CharacterSnapshot_ReconcilesEquippedReplica(bool hasWeaponState)
        {
            const uint actorId = 45;
            NetworkMeleeManager manager = CreateManager(false, true);
            NetworkMeleeController controller = CreateSnapshotController(actorId, isServer: false);
            manager.RegisterController(actorId, controller);
            MeleeWeapon weapon = CreateComboWeapon(out _, out _);
            NetworkMeleeManager.RegisterMeleeWeapon(weapon);
            Character replica = controller.GetComponent<Character>();
            manager.ReceiveWeaponState(actorId, new NetworkMeleeWeaponState { WeaponHash = weapon.Id.Hash });
            Assert.That(replica.Combat.IsEquipped(weapon), Is.True);

            NetworkMeleeCharacterSnapshot snapshot = NetworkMeleeCharacterSnapshot.Create(actorId);
            snapshot.HasWeaponState = hasWeaponState;
            snapshot.WeaponState = NetworkMeleeWeaponState.None;
            manager.ReceiveCharacterSnapshot(RoundTrip(snapshot));

            Assert.That(replica.Combat.IsEquipped(weapon), Is.EqualTo(!hasWeaponState),
                "Only a snapshot carrying explicit weapon zero may unequip the replica.");
        }

        [TestCase(false, TestName = "CharacterSnapshot_OmittedWeaponPreservesPendingEquip")]
        [TestCase(true, TestName = "CharacterSnapshot_ConfirmedUnequipSupersedesPendingEquip")]
        public void CharacterSnapshot_ReconcilesPendingWeapon(bool hasWeaponState)
        {
            const uint actorId = 45;
            NetworkMeleeManager manager = CreateManager(false, true);
            MeleeWeapon weapon = CreateComboWeapon(out _, out _);
            Assert.That(weapon.Id.Hash, Is.Not.Zero);
            Assert.That(NetworkMeleeManager.GetMeleeWeaponByHash(weapon.Id.Hash), Is.Null);
            manager.ReceiveWeaponState(actorId, new NetworkMeleeWeaponState { WeaponHash = weapon.Id.Hash });

            NetworkMeleeCharacterSnapshot snapshot = NetworkMeleeCharacterSnapshot.Create(actorId);
            snapshot.HasWeaponState = hasWeaponState;
            snapshot.WeaponState = NetworkMeleeWeaponState.None;
            manager.ReceiveCharacterSnapshot(snapshot);

            NetworkMeleeManager.RegisterMeleeWeapon(weapon);
            NetworkMeleeController controller = CreateSnapshotController(actorId, isServer: false);
            manager.RegisterController(actorId, controller);
            Assert.That(controller.GetComponent<Character>().Combat.IsEquipped(weapon),
                Is.EqualTo(!hasWeaponState), "An unknown snapshot must not erase the last confirmed pending equip.");
        }

        [TestCase(false, true, true)]   // connected owner
        [TestCase(true, true, true)]    // host is the parrier
        [TestCase(true, false, false)]  // host/dedicated copy of a remote parrier
        [TestCase(false, false, false)] // bystander
        public void ParryCounter_AppliedRunsOnlyForTheParriersOwner(bool server, bool owner, bool expectRun)
        {
            var parrier = CreateSnapshotController(1001, server);
            parrier.Initialize(server, owner);
            SetPrivateField(parrier.GetComponent<NetworkCharacter>(), "m_RuntimeIsOwner", owner);
            var attacker = CreateSnapshotController(2001, server);
            var endpoint = attacker.gameObject.AddComponent<NetworkActionEndpoint>();
            SetPrivateField(endpoint, "m_EndpointId", "test.attacker");
            endpoint.ApplyTransportNetworkIdentity(2001, false, 0, false);
            var action = AssetDatabase.LoadAssetAtPath<NetworkActionDefinition>(
                "Assets/Arawn/NetworkingLayerForGC2/Melee/NetworkAction_ParryCounter.asset");
            Assert.That(action, Is.Not.Null);
            SetPrivateField(endpoint, "m_Actions", new[] { new NetworkActionBinding(action) });
            var packet = new NetworkActionBroadcast {
                ActorNetworkId = 1001, TargetNetworkId = 2001, ActionId = action.ActionId,
                ActionHash = action.ActionHash, SchemaVersion = action.SchemaVersion, EndpointHash = endpoint.EndpointHash
            };
            var select = typeof(InstructionNetworkPlayParryCounter).GetMethod("TryGetLocalParrier",
                BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(select, Is.Not.Null);
            object[] arguments = { NetworkActionExecutionContext.FromBroadcast(in packet, parrier.gameObject, attacker.gameObject), null };
            Assert.That(select.Invoke(null, arguments), Is.EqualTo(expectRun));
            if (expectRun) Assert.That(arguments[1], Is.SameAs(parrier));
            packet.IsSnapshot = true;
            arguments[0] = NetworkActionExecutionContext.FromBroadcast(in packet, parrier.gameObject, attacker.gameObject);
            Assert.That(select.Invoke(null, arguments), Is.False, "Late join must not play a counter");
        }

        [Test]
        public void ParryCounter_CatalogResolvesOffComboSkillAndReactionOnlyForConfiguredWeapon()
        {
            var manager = CreateManager(true, true);
            var sword = Track(ScriptableObject.CreateInstance<MeleeWeapon>());
            var other = Track(ScriptableObject.CreateInstance<MeleeWeapon>());
            var skill = Track(ScriptableObject.CreateInstance<Skill>());
            skill.name = "QA Standalone Counter";
            var reaction = Track(ScriptableObject.CreateInstance<TestReaction>());
            reaction.name = "QA Counter Victim";
            SetPrivateField(skill, "m_SyncReaction", reaction);
            int hash = StableHashUtility.GetStableHash(skill.name);
            Assert.That(NetworkMeleeManager.GetSkillByHash(hash), Is.Null);
            SetPrivateField(manager, "m_ParryCounters", new[] {
                new NetworkMeleeParryCounterSet { Weapon = sword, Skills = new[] { null, skill, skill } }
            });
            manager.Initialize(true, true);
            Assert.That(NetworkMeleeManager.GetSkillByHash(hash), Is.SameAs(skill));
            Assert.That(NetworkMeleeManager.GetReactionByHash(StableHashUtility.GetStableHash(reaction.name)), Is.SameAs(reaction));
            Assert.That(InvokePrivateResult<Skill>(manager, "PickParryCounterSkill", sword), Is.SameAs(skill));
            Assert.That(InvokePrivateResult<Skill>(manager, "PickParryCounterSkill", other), Is.Null);
            var conflict = Track(ScriptableObject.CreateInstance<Skill>());
            conflict.name = skill.name;
            NetworkMeleeManager.RegisterSkill(conflict);
            Assert.That(InvokePrivateResult<Skill>(manager, "FindParryCounterSkill", sword, hash), Is.Null,
                "Do not validate a different counter asset than hit resolution would use");
            Assert.That(InvokePrivateResult<Skill>(manager, "PickParryCounterSkill", sword), Is.Null);
            NetworkMeleeManager.UnregisterSkill(conflict);
            SetPrivateField(manager, "m_ParryCounters", new NetworkMeleeParryCounterSet[0]);
            manager.Initialize(true, true);
            Assert.That(NetworkMeleeManager.GetSkillByHash(hash), Is.Null, "Removing the catalog must not leave a globally playable Skill");
        }

        private NetworkMeleeController CreateSnapshotController(uint actorId, bool isServer)
        {
            GameObject actor = Track(new GameObject("Melee Snapshot Actor"));
            EditModeLifecycle.AddComponent<Character>(actor);
            NetworkCharacter identity = EditModeLifecycle.AddComponent<NetworkCharacter>(actor);
            SetPrivateField(identity, "m_ActorType", NetworkCharacterActorType.PlayerOwned);
            identity.SetManualNetworkId(actorId);
            NetworkMeleeController controller = EditModeLifecycle.AddComponent<NetworkMeleeController>(actor);
            controller.Initialize(isServer, isLocalClient: false);
            return controller;
        }

        [Test]
        public void AuthoritativeUnregister_RemovesCharacterFromLateJoinSnapshots()
        {
            NetworkMeleeManager manager = CreateManager(true, false);
            NetworkMeleeController controller = CreateController("Melee Snapshot Despawn");
            manager.RegisterController(45, controller);
            manager.RecordAuthoritativeWeaponState(
                45,
                new NetworkMeleeWeaponState { WeaponHash = 700 });

            Assert.That(manager.CaptureCharacterSnapshots(), Has.Length.EqualTo(1));

            manager.UnregisterController(45);

            Assert.That(manager.CaptureCharacterSnapshots(), Is.Empty);
            IDictionary pending = GetPrivateField<IDictionary>(manager, "m_PendingCharacterStates");
            Assert.That(pending.Contains(45u), Is.False);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void HitRouting_ClientAndHost_PresentsOnceAndNotifiesBothRoles(bool isHost)
        {
            NetworkMeleeManager manager = CreateManager(isHost, true);
            NetworkMeleeController attacker = CreateController("Melee Attacker");
            NetworkMeleeController target = CreateController("Melee Target");
            manager.RegisterController(1, attacker);
            manager.RegisterController(2, target);

            int attackerConfirmations = 0;
            int targetConfirmations = 0;
            int presentations = 0;
            attacker.OnHitConfirmed += _ => attackerConfirmations++;
            target.OnHitConfirmed += _ => targetConfirmations++;
            manager.OnHitPresentationRequested += context =>
            {
                presentations++;
                context.Handled = true;
            };

            manager.ReceiveHitBroadcast(new NetworkMeleeHitBroadcast
            {
                AttackerNetworkId = 1,
                TargetNetworkId = 2,
                HitPoint = Vector3.one,
                StrikeDirection = Vector3.forward,
                SkillHash = 555,
                BlockResult = (byte)NetworkBlockResult.Blocked
            });

            Assert.That(attackerConfirmations, Is.EqualTo(1));
            Assert.That(targetConfirmations, Is.EqualTo(1));
            Assert.That(presentations, Is.EqualTo(1));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void HostDiagnosticTracing_DoesNotAlterExactOnceHitRouting(bool diagnosticsEnabled)
        {
            SetForcedDiagnostics(diagnosticsEnabled);
            NetworkMeleeManager manager = CreateManager(true, true);
            SetPrivateField(manager, "m_LogHitBroadcasts", diagnosticsEnabled);
            SetPrivateField(manager, "m_LogMeleeFlow", diagnosticsEnabled);
            SetPrivateField(manager, "m_LogSkillFlowDiagnostics", diagnosticsEnabled);

            GameObject attackerObject = Track(new GameObject("Melee Host Diagnostic Attacker"));
            EditModeLifecycle.AddComponent<Character>(attackerObject);
            NetworkCharacter attackerCharacter = EditModeLifecycle.AddComponent<NetworkCharacter>(attackerObject);
            attackerCharacter.SetManualNetworkId(3);
            NetworkMeleeController attacker = EditModeLifecycle.AddComponent<NetworkMeleeController>(attackerObject);
            attacker.Initialize(true, true);
            SetPrivateField(attacker, "m_LogMeleeSync", diagnosticsEnabled);

            GameObject targetObject = Track(new GameObject("Melee Host Diagnostic Remote Target"));
            EditModeLifecycle.AddComponent<Character>(targetObject);
            NetworkCharacter targetCharacter = EditModeLifecycle.AddComponent<NetworkCharacter>(targetObject);
            targetCharacter.SetManualNetworkId(4);
            NetworkMeleeController target = EditModeLifecycle.AddComponent<NetworkMeleeController>(targetObject);
            target.Initialize(true, false);
            SetPrivateField(target, "m_LogMeleeSync", diagnosticsEnabled);

            manager.RegisterController(3, attacker);
            manager.RegisterController(4, target);

            int attackerConfirmations = 0;
            int targetConfirmations = 0;
            int presentations = 0;
            attacker.OnHitConfirmed += _ => attackerConfirmations++;
            target.OnHitConfirmed += _ => targetConfirmations++;
            manager.OnHitPresentationRequested += context =>
            {
                presentations++;
                context.Handled = true;
            };

            manager.ReceiveHitBroadcast(new NetworkMeleeHitBroadcast
            {
                AttackerNetworkId = 3,
                TargetNetworkId = 4,
                HitPoint = Vector3.up,
                StrikeDirection = Vector3.forward,
                SkillHash = 556,
                BlockResult = (byte)NetworkBlockResult.None
            });

            Assert.That(attackerConfirmations, Is.EqualTo(1));
            Assert.That(targetConfirmations, Is.EqualTo(1));
            Assert.That(presentations, Is.EqualTo(1));
            Assert.That(GetPrivateField<IList>(manager, "m_PendingHitBroadcasts"), Is.Empty);
        }

        [Test]
        public void HitRouting_SelfHit_UsesOneCombinedPresentationPath()
        {
            NetworkMeleeManager manager = CreateManager(false, true);
            NetworkMeleeController controller = CreateController("Melee Self Hit");
            manager.RegisterController(8, controller);

            int confirmations = 0;
            int presentations = 0;
            controller.OnHitConfirmed += _ => confirmations++;
            manager.OnHitPresentationRequested += context =>
            {
                presentations++;
                context.Handled = true;
            };

            manager.ReceiveHitBroadcast(new NetworkMeleeHitBroadcast
            {
                AttackerNetworkId = 8,
                TargetNetworkId = 8,
                HitPoint = Vector3.zero,
                StrikeDirection = Vector3.right,
                SkillHash = 777
            });

            Assert.That(confirmations, Is.EqualTo(1));
            Assert.That(presentations, Is.EqualTo(1));
        }

        [Test]
        public void ConfirmedParry_ResolvesAuthoredShieldEffectOnConnectedPeer()
        {
            AssertShieldParryPresentation(isHost: false, NetworkBlockResult.Parried, handled: false, expected: 1);
        }

        [Test]
        public void ConfirmedParry_ResolvesShieldEffectAfterOptimisticAttackFeedback()
        {
            AssertShieldParryPresentation(isHost: false, NetworkBlockResult.Parried, handled: false,
                expected: 1, afterOptimisticHit: true);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ConfirmedParry_WaitsForLateDefenderWithoutRepeatingHitCallbacks(bool afterOptimisticHit)
        {
            AssertShieldParryPresentation(false, NetworkBlockResult.Parried, false, 1,
                afterOptimisticHit: afterOptimisticHit, lateDefender: true);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ConfirmedParry_PresentsOnReadyDefenderWhileOptionalSnapshotWaits(bool afterOptimisticHit)
        {
            AssertShieldParryPresentation(false, NetworkBlockResult.Parried, false, 1,
                afterOptimisticHit: afterOptimisticHit, pendingOptionalSnapshot: true);
        }

        [Test]
        public void ConfirmedParry_DoesNotPlayPreviousShieldDuringReplicatedEquip()
        {
            AssertShieldParryPresentation(false, NetworkBlockResult.Parried, false, 1, switchingShield: true);
        }

        [Test]
        public void ConfirmedParry_OffersOutcomeOverrideAfterOptimisticAttackFeedback()
        {
            AssertShieldParryPresentation(false, NetworkBlockResult.Parried, true, 0, afterOptimisticHit: true);
        }

        [TestCase(true, NetworkBlockResult.Parried, false)]
        [TestCase(false, NetworkBlockResult.None, false)]
        [TestCase(false, NetworkBlockResult.Parried, true)]
        public void ShieldParryEffect_RespectsAuthorityOutcomeAndCustomPresentation(
            bool isHost, NetworkBlockResult result, bool handled)
        {
            AssertShieldParryPresentation(isHost, result, handled, expected: 0);
        }

        private void AssertShieldParryPresentation(
            bool isHost, NetworkBlockResult result, bool handled, int expected,
            bool afterOptimisticHit = false, bool lateDefender = false, bool switchingShield = false,
            bool pendingOptionalSnapshot = false)
        {
            NetworkMeleeManager manager = CreateManager(isHost, true);
            NetworkCharacter attacker = CreateParticipant("Shield VFX Attacker", 41, out _);
            NetworkCharacter defender = CreateParticipant("Shield VFX Defender", 42, out Character character);
            if (!lateDefender) Assert.That(manager.GetCharacterByNetworkId(42), Is.SameAs(defender));

            var shield = Track(ScriptableObject.CreateInstance<Shield>());
            var effect = new EffectArgsProbe();
            var response = GetPrivateField<ShieldResponseParry>(shield, "m_Parry");
            typeof(TShieldResponse).GetField("m_Effect", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(response, new PropertyGetGameObject(effect));
            NetworkMeleeController defenderController = defender.GetComponent<NetworkMeleeController>();
            var originalEffect = new EffectArgsProbe();
            if (switchingShield)
            {
                var previous = Track(ScriptableObject.CreateInstance<Shield>());
                var previousResponse = GetPrivateField<ShieldResponseParry>(previous, "m_Parry");
                typeof(TShieldResponse).GetField("m_Effect", BindingFlags.Instance | BindingFlags.NonPublic)
                    .SetValue(previousResponse, new PropertyGetGameObject(originalEffect));
                character.Combat.Block.SetShield(previous);
                SetPrivateField(defenderController, "m_RemoteWeaponApplyVersion", 1u);
                SetPrivateField(defenderController, "m_RemoteWeaponApplyRunning", true);
            }
            else character.Combat.Block.SetShield(shield);
            int guardSnapshots = 0;
            if (pendingOptionalSnapshot)
            {
                defenderController.OnBlockStateChanged += _ => guardSnapshots++;
                // A regular stock Melee participant has no Free Flow adapter. A full snapshot
                // still carries default weapon/guard state and an optional Free Flow clear.
                manager.ReceiveCharacterSnapshot(NetworkMeleeCharacterSnapshot.Create(42));
                Assert.That(guardSnapshots, Is.EqualTo(1));
                Assert.That(character.Combat.Block.Shield, Is.SameAs(shield));
            }
            int confirmedOverrides = 0;
            int defenderConfirmations = 0;
            defenderController.OnHitConfirmed += _ => defenderConfirmations++;
            manager.OnHitPresentationRequested += context =>
            {
                if (context.Broadcast.BlockResult != (byte)NetworkBlockResult.Parried) return;
                Assert.That(context.IsConfirmedParryAfterPrediction, Is.EqualTo(afterOptimisticHit));
                confirmedOverrides++;
                context.Handled = handled;
            };
            var hit = new NetworkMeleeHitBroadcast
            {
                AttackerNetworkId = 41,
                TargetNetworkId = 42,
                SkillHash = 555,
                HitPoint = Vector3.one,
                BlockResult = (byte)result
            };
            if (afterOptimisticHit) InvokePrivate(manager, "RequestConfirmedHitFeedback", hit);
            else manager.ReceiveHitBroadcast(hit);

            if (lateDefender) manager.RegisterController(42, defenderController);
            if (switchingShield)
            {
                Assert.That(originalEffect.Calls, Is.Zero, "Never use the shield being replaced.");
                character.Combat.Block.SetShield(shield);
                SetPrivateField(defenderController, "m_AppliedRemoteWeaponVersion", 1u);
                SetPrivateField(defenderController, "m_RemoteWeaponApplyRunning", false);
            }
            InvokePrivate(manager, "FlushPendingTransientBroadcasts");
            InvokePrivate(manager, "FlushPendingTransientBroadcasts");

            Assert.That(defenderConfirmations, Is.EqualTo(afterOptimisticHit ? 0 : 1));
            if (handled && result == NetworkBlockResult.Parried) Assert.That(confirmedOverrides, Is.EqualTo(1));
            Assert.That(effect.Calls, Is.EqualTo(expected));
            if (pendingOptionalSnapshot)
            {
                InvokePrivate(manager, "FlushPendingCharacterStates");
                Assert.That(guardSnapshots, Is.EqualTo(1), "Retrying optional state must not redeliver guard state.");
            }
            if (expected == 1)
            {
                Assert.That(effect.Self, Is.SameAs(defender.gameObject));
                Assert.That(effect.Target, Is.SameAs(attacker.gameObject));
            }

            NetworkCharacter CreateParticipant(string name, uint id, out Character gc2)
            {
                GameObject root = Track(new GameObject(name));
                gc2 = EditModeLifecycle.AddComponent<Character>(root);
                NetworkCharacter identity = EditModeLifecycle.AddComponent<NetworkCharacter>(root);
                identity.SetManualNetworkId(id);
                NetworkMeleeController controller = EditModeLifecycle.AddComponent<NetworkMeleeController>(root);
                controller.Initialize(isHost, false);
                if (!lateDefender || id != 42) manager.RegisterController(id, controller);
                return identity;
            }
        }

        private sealed class EffectArgsProbe : GetGameObjectInstance
        {
            public int Calls;
            public GameObject Self, Target;
            public override GameObject Get(Args args)
            {
                Calls++;
                Self = args.Self;
                Target = args.Target;
                return null;
            }
        }

        [Test]
        public void SkillHitAudioSelection_UsesAuthoritativeBlockOutcome()
        {
            var effects = new SkillEffects();
            AudioClip hit = Track(AudioClip.Create("Melee Hit", 32, 1, 8000, false));
            AudioClip blocked = Track(AudioClip.Create("Melee Blocked", 32, 1, 8000, false));
            AudioClip parried = Track(AudioClip.Create("Melee Parried", 32, 1, 8000, false));

            SetPrivateField(effects, "m_SoundHit", new PropertyGetAudio(hit));
            SetPrivateField(effects, "m_SoundBlocked", new PropertyGetAudio(blocked));
            SetPrivateField(effects, "m_SoundParried", new PropertyGetAudio(parried));

            MethodInfo selector = typeof(NetworkMeleeManager).GetMethod(
                "ResolveSkillHitAudioClip",
                BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(selector, Is.Not.Null, "Missing presentation-safe Skill audio selector");

            AudioClip Resolve(NetworkBlockResult result) =>
                (AudioClip)selector.Invoke(null, new object[] { effects, Args.EMPTY, result });

            Assert.That(Resolve(NetworkBlockResult.None), Is.SameAs(hit));
            Assert.That(Resolve(NetworkBlockResult.BlockBroken), Is.SameAs(hit));
            Assert.That(Resolve(NetworkBlockResult.Blocked), Is.SameAs(blocked));
            Assert.That(Resolve(NetworkBlockResult.Parried), Is.SameAs(parried));
        }

        [Test]
        public void PendingHit_DeliversOnlyMissingRoleWhenControllerRegisters()
        {
            NetworkMeleeManager manager = CreateManager(false, true);
            NetworkMeleeController attacker = CreateController("Melee Ready Attacker");
            manager.RegisterController(11, attacker);

            int attackerConfirmations = 0;
            int targetConfirmations = 0;
            int presentations = 0;
            attacker.OnHitConfirmed += _ => attackerConfirmations++;
            manager.OnHitPresentationRequested += context =>
            {
                presentations++;
                context.Handled = true;
            };

            var broadcast = new NetworkMeleeHitBroadcast
            {
                AttackerNetworkId = 11,
                TargetNetworkId = 12,
                HitPoint = Vector3.one,
                StrikeDirection = Vector3.forward,
                SkillHash = 808
            };

            manager.ReceiveHitBroadcast(broadcast);

            Assert.That(attackerConfirmations, Is.EqualTo(1));
            Assert.That(presentations, Is.EqualTo(1));
            Assert.That(
                GetPrivateField<IList>(manager, "m_PendingHitBroadcasts").Count,
                Is.EqualTo(1));

            NetworkMeleeController target = CreateController("Melee Late Target");
            target.OnHitConfirmed += _ => targetConfirmations++;
            manager.RegisterController(12, target);

            Assert.That(attackerConfirmations, Is.EqualTo(1),
                "Flushing the target role must not replay attacker presentation/confirmation.");
            Assert.That(targetConfirmations, Is.EqualTo(1));
            Assert.That(presentations, Is.EqualTo(1));
            Assert.That(GetPrivateField<IList>(manager, "m_PendingHitBroadcasts").Count, Is.Zero);

            InvokePrivate(manager, "FlushPendingTransientBroadcasts");
            Assert.That(attackerConfirmations, Is.EqualTo(1));
            Assert.That(targetConfirmations, Is.EqualTo(1));
            Assert.That(presentations, Is.EqualTo(1));
        }

        [Test]
        public void PendingHit_RegistrationInsideCallbackDoesNotRepeatPresentation()
        {
            NetworkMeleeManager manager = CreateManager(false, true);
            NetworkMeleeController attacker = CreateController("Late attacker");
            NetworkMeleeController target = CreateController("Nested target");
            int notifications = 0;
            int presentations = 0;
            attacker.OnHitConfirmed += _ =>
            {
                if (++notifications == 1) manager.RegisterController(42, target);
            };
            manager.OnHitPresentationRequested += context =>
            {
                presentations++;
                context.Handled = true;
            };
            manager.ReceiveHitBroadcast(new NetworkMeleeHitBroadcast
            {
                AttackerNetworkId = 41, TargetNetworkId = 42, SkillHash = 808,
                BlockResult = (byte)NetworkBlockResult.Parried
            });
            manager.RegisterController(41, attacker);
            Assert.That(notifications, Is.EqualTo(1));
            Assert.That(presentations, Is.EqualTo(1));
            Assert.That(GetPrivateField<IList>(manager, "m_PendingHitBroadcasts"), Is.Empty);
        }

        [Test]
        public void PendingSelfHit_RegistersAsOneCombinedDelivery()
        {
            NetworkMeleeManager manager = CreateManager(false, true);
            int presentations = 0;
            manager.OnHitPresentationRequested += context =>
            {
                presentations++;
                context.Handled = true;
            };

            manager.ReceiveHitBroadcast(new NetworkMeleeHitBroadcast
            {
                AttackerNetworkId = 21,
                TargetNetworkId = 21,
                SkillHash = 909
            });

            NetworkMeleeController controller = CreateController("Melee Late Self Target");
            int confirmations = 0;
            controller.OnHitConfirmed += _ => confirmations++;
            manager.RegisterController(21, controller);

            Assert.That(confirmations, Is.EqualTo(1));
            Assert.That(presentations, Is.EqualTo(1));
            Assert.That(GetPrivateField<IList>(manager, "m_PendingHitBroadcasts").Count, Is.Zero);

            InvokePrivate(manager, "FlushPendingTransientBroadcasts");
            Assert.That(confirmations, Is.EqualTo(1));
            Assert.That(presentations, Is.EqualTo(1));
        }

        [Test]
        public void PendingReaction_FlushesOnceAfterTargetRoleRegisters()
        {
            NetworkMeleeManager manager = CreateManager(false, true);
            var broadcast = new NetworkReactionBroadcast
            {
                CharacterNetworkId = 31,
                FromNetworkId = 32,
                Sequence = 17,
                Direction = NetworkReactionBroadcast.CompressDirection(Vector3.up),
                DirectionY = NetworkReactionBroadcast.CompressDirectionY(Vector3.up),
                Power = NetworkReactionBroadcast.CompressPower(3f)
            };

            manager.ReceiveReactionBroadcast(broadcast);
            Assert.That(
                GetPrivateField<IList>(manager, "m_PendingReactionBroadcasts").Count,
                Is.EqualTo(1));

            GameObject targetObject = Track(new GameObject("Melee Late Reaction Target"));
            EditModeLifecycle.AddComponent<Character>(targetObject);
            NetworkCharacter networkCharacter = EditModeLifecycle.AddComponent<NetworkCharacter>(targetObject);
            networkCharacter.SetManualNetworkId(31);
            NetworkMeleeController controller = EditModeLifecycle.AddComponent<NetworkMeleeController>(targetObject);
            controller.Initialize(false, false);
            int received = 0;
            controller.OnReactionReceived += _ => received++;

            manager.RegisterController(31, controller);

            Assert.That(received, Is.EqualTo(1));
            Assert.That(GetPrivateField<IList>(manager, "m_PendingReactionBroadcasts").Count, Is.Zero);

            InvokePrivate(manager, "FlushPendingTransientBroadcasts");
            Assert.That(received, Is.EqualTo(1));
        }

        [TestCase(false, false, TestName = "PendingEquipmentReaction_StanceWaitsForWeaponThenPlaysOnce")]
        [TestCase(true, false, TestName = "PendingEquipmentReaction_ExplicitShieldPlaysImmediatelyAndUnequipDoesNotWait")]
        [TestCase(false, true, TestName = "PendingEquipmentReaction_UnknownSnapshotKeepsStanceWaitingForKnownWeapon")]
        public void PendingEquipmentReaction(bool explicitShield, bool receiveUnknownSnapshot)
        {
            const uint sourceId = 71;
            const uint targetId = 72;
            NetworkMeleeManager manager = CreateManager(false, true);
            NetworkMeleeController source = RegisterReplica(sourceId, "Reaction Source");
            NetworkMeleeController target = RegisterReplica(targetId, "Reaction Target");
            Character character = target.GetComponent<Character>();
            Assert.That(target.IsServer || target.IsLocalClient, Is.False);
            Assert.That(manager.GetCharacterByNetworkId(targetId), Is.SameAs(target.GetComponent<NetworkCharacter>()));
            Assert.That(manager.GetCharacterByNetworkId(sourceId), Is.SameAs(source.GetComponent<NetworkCharacter>()));
            Assert.That(character.Combat.RequestStance<MeleeStance>().Character, Is.SameAs(character));

            var oldPlayback = new ReactionPlaybackProbe();
            var newPlayback = new ReactionPlaybackProbe();
            MeleeWeapon oldWeapon = CreateWeapon("Pending Equipment Old Weapon", oldPlayback);
            MeleeWeapon newWeapon = CreateWeapon("Pending Equipment New Weapon", newPlayback);
            NetworkMeleeManager.RegisterMeleeWeapon(oldWeapon);
            manager.ReceiveWeaponState(targetId, new NetworkMeleeWeaponState { WeaponHash = oldWeapon.Id.Hash });
            Assert.That(character.Combat.IsEquipped(oldWeapon), Is.True);

            int pendingHash = newWeapon.Id.Hash;
            Assert.That(pendingHash, Is.Not.Zero.And.Not.EqualTo(oldWeapon.Id.Hash));
            Assert.That(NetworkMeleeManager.GetMeleeWeaponByHash(pendingHash), Is.Null);
            manager.ReceiveWeaponState(targetId, new NetworkMeleeWeaponState { WeaponHash = pendingHash });
            var pendingStates = GetPrivateField<IDictionary>(manager, "m_PendingCharacterStates");
            Assert.That(pendingStates.Contains(targetId), Is.True);
            var pending = (NetworkMeleeCharacterSnapshot)pendingStates[targetId];
            Assert.That(pending.HasWeaponState, Is.True);
            Assert.That(pending.WeaponState.WeaponHash, Is.EqualTo(pendingHash));
            Assert.That(character.Combat.GetActiveWeapon<MeleeWeapon>(), Is.SameAs(oldWeapon));

            var received = new List<uint>();
            target.OnReactionReceived += value => received.Add(value.Sequence);
            var broadcast = new NetworkReactionBroadcast
            {
                CharacterNetworkId = targetId,
                FromNetworkId = sourceId,
                Sequence = 17,
                PlaybackKind = NetworkReactionPlaybackKind.Stance,
                Direction = NetworkReactionBroadcast.CompressDirection(Vector3.up),
                DirectionY = NetworkReactionBroadcast.CompressDirectionY(Vector3.up),
                Power = NetworkReactionBroadcast.CompressPower(3f)
            };

            if (explicitShield)
            {
                var explicitPlayback = new ReactionPlaybackProbe();
                broadcast.ReactionHash = NetworkMeleeManager.GetReactionHash(
                    CreateReaction("Pending Equipment Explicit Shield Reaction", explicitPlayback));
                Assert.That(broadcast.ReactionHash, Is.Not.Zero);
                broadcast.PlaybackKind = NetworkReactionPlaybackKind.DirectShield;
                manager.ReceiveReactionBroadcast(broadcast);
                AssertPlayedOnce(explicitPlayback);
                Assert.That(received, Is.EqualTo(new uint[] { 17 }));
                Assert.That(pendingStates.Contains(targetId), Is.True, "Shield playback must not consume pending equipment.");

                manager.ReceiveWeaponState(targetId, NetworkMeleeWeaponState.None);
                Assert.That(pendingStates.Contains(targetId), Is.False, "Confirmed unequip supersedes the pending nonzero state.");
                Assert.That(character.Combat.GetActiveWeapon<MeleeWeapon>(), Is.Null);
                broadcast.Sequence++;
                broadcast.ReactionHash = 0;
                broadcast.PlaybackKind = NetworkReactionPlaybackKind.Stance;
                manager.ReceiveReactionBroadcast(broadcast);
                Assert.That(received, Is.EqualTo(new uint[] { 17, 18 }), "An explicitly unarmed replica is ready immediately.");
                InvokePrivate(manager, "FlushPendingTransientBroadcasts");
                Assert.That(explicitPlayback.Calls, Is.EqualTo(1));
                Assert.That(oldPlayback.Calls + newPlayback.Calls, Is.Zero);
                return;
            }

            if (receiveUnknownSnapshot)
            {
                manager.ReceiveCharacterSnapshot(NetworkMeleeCharacterSnapshot.Create(targetId));
                Assert.That(character.Combat.GetActiveWeapon<MeleeWeapon>(), Is.SameAs(oldWeapon),
                    "The snapshot must not unequip an existing weapon while a confirmed replacement is pending.");
            }

            manager.ReceiveReactionBroadcast(broadcast);
            InvokePrivate(manager, "FlushPendingTransientBroadcasts");
            int oldPlaysWhilePending = oldPlayback.Calls;
            int newPlaysWhilePending = newPlayback.Calls;

            // Resolve the real pending state and retry the original event without resending it.
            NetworkMeleeManager.RegisterMeleeWeapon(newWeapon);
            InvokePrivate(manager, "FlushPendingCharacterStates");
            if (receiveUnknownSnapshot && pendingStates.Contains(targetId))
            {
                // The Free Flow reset may still wait for an optional adapter, not for equipment.
                var remaining = (NetworkMeleeCharacterSnapshot)pendingStates[targetId];
                Assert.That(remaining.HasWeaponState || remaining.HasBlockState, Is.False);
            }
            else
            {
                Assert.That(pendingStates.Contains(targetId), Is.False);
            }
            Assert.That(character.Combat.GetActiveWeapon<MeleeWeapon>(), Is.SameAs(newWeapon));
            InvokePrivate(manager, "FlushPendingTransientBroadcasts");
            InvokePrivate(manager, "FlushPendingTransientBroadcasts");

            Assert.That(oldPlaysWhilePending, Is.Zero,
                "A hash-zero stance reaction must not play the old weapon's authored reaction while known replacement equipment is pending.");
            Assert.That(newPlaysWhilePending, Is.Zero);
            Assert.That(oldPlayback.Calls, Is.Zero);
            AssertPlayedOnce(newPlayback);
            Assert.That(received, Is.EqualTo(new uint[] { 17 }));

            NetworkMeleeController RegisterReplica(uint id, string name)
            {
                var root = Track(new GameObject(name));
                EditModeLifecycle.AddComponent<Character>(root);
                EditModeLifecycle.AddComponent<NetworkCharacter>(root).SetManualNetworkId(id);
                var controller = EditModeLifecycle.AddComponent<NetworkMeleeController>(root);
                controller.Initialize(false, false);
                manager.RegisterController(id, controller);
                return controller;
            }

            MeleeWeapon CreateWeapon(string name, ReactionPlaybackProbe playback)
            {
                var weapon = Track(ScriptableObject.CreateInstance<MeleeWeapon>());
                weapon.name = name;
                const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
                typeof(TWeapon).GetField("m_Id", fields).SetValue(weapon, new UniqueID(name));
                typeof(TWeapon).GetField("m_HitReaction", fields).SetValue(weapon, CreateReaction(name + " Reaction", playback));
                return weapon;
            }

            Reaction CreateReaction(string name, ReactionPlaybackProbe playback)
            {
                var reaction = Track(ScriptableObject.CreateInstance<TestReaction>());
                reaction.name = name;
                const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
                // GC2 evaluates speed in Reaction.Run, not during selection or OnReactionReceived.
                // No clip is needed to observe the authored reaction executing in EditMode.
                typeof(Reaction).GetField("m_ReactionList", fields).SetValue(reaction, new ReactionList(new ReactionItem()));
                typeof(Reaction).GetField("m_Speed", fields).SetValue(reaction, new PropertyGetDecimal(playback));
                return reaction;
            }

            void AssertPlayedOnce(ReactionPlaybackProbe playback)
            {
                Assert.That(playback.Calls, Is.EqualTo(1));
                Assert.That(playback.Self, Is.SameAs(target.gameObject));
                Assert.That(playback.Target, Is.SameAs(source.gameObject));
            }
        }

        [TestCase(17u, 18u, false)]
        [TestCase(17u, 17u, true)]
        [TestCase(17u, 16u, true)]
        [TestCase(0u, 18u, true)]
        [TestCase(17u, 0u, true)]
        public void ReplicaReactionQueue_OnlyStrictlyNewerKnownSequenceRetiresFallback(
            uint fallbackSequence, uint successorSequence, bool keepFallback)
        {
            const uint id = 83;
            var manager = CreateManager(false, true);
            var reaction = Track(ScriptableObject.CreateInstance<TestReaction>());
            reaction.name = "Queued replica successor";
            int hash = NetworkMeleeManager.GetReactionHash(reaction);
            Assert.That(hash, Is.Not.Zero);

            // Neither reaction can route yet. Supersession happens on receipt, not playback.
            manager.ReceiveReactionBroadcast(ReplicaReaction(id, fallbackSequence));
            manager.ReceiveReactionBroadcast(ReplicaReaction(id, successorSequence, hash));
            var received = new List<uint>();
            var replica = CreateReactionQueueReplica(id, received);
            manager.RegisterController(id, replica);
            InvokePrivate(manager, "FlushPendingTransientBroadcasts");

            Assert.That(received, Is.EqualTo(keepFallback
                ? new[] { fallbackSequence, successorSequence }
                : new[] { successorSequence }));
        }

        [Test]
        public void ReplicaReactionQueue_ReentrantSuccessorDoesNotSkipFollowingEntry()
        {
            const uint heldId = 84;
            const uint lateId = 85;
            var manager = CreateManager(false, true);
            var reaction = Track(ScriptableObject.CreateInstance<TestReaction>());
            reaction.name = "Reentrant replica successor";
            int hash = NetworkMeleeManager.GetReactionHash(reaction);
            Assert.That(hash, Is.Not.Zero);
            var heldReceived = new List<uint>();
            var held = CreateReactionQueueReplica(heldId, heldReceived);
            manager.RegisterController(heldId, held);
            manager.ReceiveWeaponState(heldId, new NetworkMeleeWeaponState { WeaponHash = 123456789 });
            manager.ReceiveReactionBroadcast(ReplicaReaction(heldId, 20));
            manager.ReceiveReactionBroadcast(ReplicaReaction(lateId, 21, hash));
            manager.ReceiveReactionBroadcast(ReplicaReaction(lateId, 22, hash));

            var lateReceived = new List<uint>();
            var late = CreateReactionQueueReplica(lateId, lateReceived);
            late.OnReactionReceived += value =>
            {
                if (value.Sequence != 21) return;
                // Retires the blocked item before the current item in the outer flush.
                manager.ReceiveReactionBroadcast(ReplicaReaction(heldId, 23, hash));
                manager.RegisterController(lateId, late);
            };
            manager.RegisterController(lateId, late);

            Assert.That(heldReceived, Is.EqualTo(new uint[] { 23 }));
            Assert.That(lateReceived, Is.EqualTo(new uint[] { 21, 22 }));
            // Confirmed unequip removes the remaining equipment gate, not the reaction.
            manager.ReceiveWeaponState(heldId, NetworkMeleeWeaponState.None);
            InvokePrivate(manager, "FlushPendingTransientBroadcasts");
            Assert.That(heldReceived, Is.EqualTo(new uint[] { 23 }));
            Assert.That(lateReceived, Is.EqualTo(new uint[] { 21, 22 }));
        }

        private NetworkMeleeController CreateReactionQueueReplica(uint id, List<uint> received)
        {
            var root = Track(new GameObject($"Replica {id}"));
            EditModeLifecycle.AddComponent<Character>(root);
            EditModeLifecycle.AddComponent<NetworkCharacter>(root).SetManualNetworkId(id);
            var replica = EditModeLifecycle.AddComponent<NetworkMeleeController>(root);
            replica.Initialize(false, false);
            replica.OnReactionReceived += value => received.Add(value.Sequence);
            return replica;
        }

        [UnityTest]
        public IEnumerator ReplicaReactionQueue_KeepsNewerPoseAfterEquipCompletes()
        {
            yield return new EnterPlayMode();
            Assert.That(Application.isPlaying, Is.True);
            var manager = Track(new GameObject("Replica presentation manager")).AddComponent<NetworkMeleeManager>();
            manager.Initialize(false, true);

            const uint replacedId = 81;
            const uint controlId = 82;
            const string markerName = "Reaction pose marker";
            var replaced = CreateReplica(replacedId);
            var control = CreateReplica(controlId);
            var fallback = CreatePoseReaction("Replica fallback clip", -1f);
            var explicitReaction = CreatePoseReaction("Replica explicit clip", 1f);
            var weapon = Track(ScriptableObject.CreateInstance<HeldEquipWeapon>());
            SetDeclaredField<TWeapon>(weapon, "m_Id", new UniqueID("Replica held-equip weapon"));
            SetDeclaredField<TWeapon>(weapon, "m_HitReaction", fallback);
            NetworkMeleeManager.RegisterMeleeWeapon(weapon);
            int explicitHash = NetworkMeleeManager.GetReactionHash(explicitReaction);
            Assert.That(explicitHash, Is.Not.Zero);

            try
            {
                var equipment = new NetworkMeleeWeaponState { WeaponHash = weapon.Id.Hash };
                manager.ReceiveWeaponState(replacedId, equipment);
                manager.ReceiveWeaponState(controlId, equipment);
                Assert.That(weapon.Started, Is.EqualTo(2), "Both stock Combat.Equip calls must enter the held equip step.");
                Assert.That(weapon.Released.Task.IsCompleted, Is.False);

                manager.ReceiveReactionBroadcast(ReplicaReaction(replacedId, uint.MaxValue));
                manager.ReceiveReactionBroadcast(ReplicaReaction(controlId, uint.MaxValue));
                Assert.That(replaced.Received, Is.Empty);
                Assert.That(control.Received, Is.Empty);

                manager.ReceiveReactionBroadcast(ReplicaReaction(replacedId, 1, explicitHash));
                Assert.That(replaced.Received, Is.EqualTo(new uint[] { 1 }));
                float deadline = Time.realtimeSinceStartup + 0.5f;
                while (replaced.Marker.localPosition.x < 0.9f && Time.realtimeSinceStartup < deadline)
                    yield return null;
                float before = replaced.Marker.localPosition.x;
                Assert.That(before, Is.GreaterThan(0.9f), "The explicit clip must evaluate while equip is still held.");
                Assert.That(weapon.Released.Task.IsCompleted, Is.False);
                Assert.That(control.Marker.localPosition.x, Is.EqualTo(0f));

                weapon.Released.SetResult(true);
                deadline = Time.realtimeSinceStartup + 0.5f;
                while (control.Marker.localPosition.x > -0.9f && Time.realtimeSinceStartup < deadline)
                    yield return null;
                yield return null;
                Assert.That(replaced.Character.Combat.IsEquipped(weapon), Is.True);
                Assert.That(control.Character.Combat.IsEquipped(weapon), Is.True);
                Assert.That(control.Marker.localPosition.x, Is.LessThan(-0.9f), "The other actor's unsuperseded fallback must evaluate.");
                Assert.That(control.Received, Is.EqualTo(new[] { uint.MaxValue }));
                float after = replaced.Marker.localPosition.x;
                Debug.Log($"[ReplicaReactionPose] playing={Application.isPlaying} explicitBefore={before:R} targetAfter={after:R} " +
                    $"controlAfter={control.Marker.localPosition.x:R} targetSequences={string.Join(",", replaced.Received)} " +
                    $"controlSequences={string.Join(",", control.Received)}");
                Assert.That(after, Is.GreaterThan(0.9f),
                    "STALE-REPLICA-POSE: the deferred weapon fallback replaced the newer explicit clip after equip.");
                Assert.That(replaced.Received, Is.EqualTo(new uint[] { 1 }));
            }
            finally
            {
                weapon.Released.TrySetResult(true);
            }

            (Character Character, Transform Marker, List<uint> Received) CreateReplica(uint id)
            {
                var root = Track(new GameObject($"Replica {id}"));
                root.SetActive(false);
                var character = root.AddComponent<Character>();
                var model = new GameObject("Model");
                model.transform.SetParent(root.transform, false);
                character.Animim.Animator = model.AddComponent<Animator>();
                var marker = new GameObject(markerName).transform;
                marker.SetParent(model.transform, false);
                var serialized = new SerializedObject(character);
                serialized.FindProperty("m_Footsteps.m_FootstepDetector").managedReferenceValue = null;
                serialized.ApplyModifiedPropertiesWithoutUndo();
                root.AddComponent<NetworkCharacter>().SetManualNetworkId(id);
                var controller = root.AddComponent<NetworkMeleeController>();
                root.SetActive(true);
                controller.Initialize(false, false);
                Assert.That(controller.IsServer || controller.IsLocalClient, Is.False);
                var received = new List<uint>();
                controller.OnReactionReceived += value => received.Add(value.Sequence);
                manager.RegisterController(id, controller);
                return (character, marker, received);
            }

            MeleeReaction CreatePoseReaction(string name, float pose)
            {
                var clip = Track(new AnimationClip { name = name });
                AnimationUtility.SetEditorCurve(clip,
                    EditorCurveBinding.FloatCurve(markerName, typeof(Transform), "m_LocalPosition.x"),
                    AnimationCurve.Constant(0f, 3f, pose));
                var item = new ReactionItem();
                var animations = GetPrivateField<ReactionAnimations>(item, "m_Animations");
                SetPrivateField(animations, "m_Animations", new[] { clip });
                var reaction = Track(ScriptableObject.CreateInstance<MeleeReaction>());
                reaction.name = name;
                SetDeclaredField<Reaction>(reaction, "m_ReactionList", new ReactionList(item));
                SetDeclaredField<Reaction>(reaction, "m_TransitionIn", 0f);
                SetDeclaredField<Reaction>(reaction, "m_UseRootMotion", false);
                return reaction;
            }
        }

        private sealed class HeldEquipWeapon : MeleeWeapon
        {
            public readonly TaskCompletionSource<bool> Released = new();
            public int Started { get; private set; }

            public override async Task RunOnEquip(Character character, Args args)
            {
                Started++;
                await Released.Task;
                await base.RunOnEquip(character, args);
            }
        }

        private static NetworkReactionBroadcast ReplicaReaction(uint actor, uint sequence, int hash = 0) => new()
        {
            CharacterNetworkId = actor,
            Sequence = sequence,
            ReactionHash = hash,
            PlaybackKind = hash == 0 ? NetworkReactionPlaybackKind.Stance : NetworkReactionPlaybackKind.DirectShield,
            Direction = NetworkReactionBroadcast.CompressDirection(Vector3.forward),
            Power = NetworkReactionBroadcast.CompressPower(3f)
        };

        private static void SetDeclaredField<TDeclaring>(TDeclaring target, string name, object value)
        {
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            FieldInfo field = typeof(TDeclaring).GetField(name, fields);
            Assert.That(field, Is.Not.Null, $"Missing field {name}");
            field.SetValue(target, value);
        }

        private sealed class ReactionPlaybackProbe : GetDecimalConstantOne
        {
            public int Calls;
            public GameObject Self, Target;

            public override double Get(Args args)
            {
                Calls++;
                Self = args.Self;
                Target = args.Target;
                return 1;
            }
        }

        [Test]
        public void PendingTransient_ExpiresInsteadOfReplayingOldCombat()
        {
            NetworkMeleeManager manager = CreateManager(false, true);
            manager.ReceiveHitBroadcast(new NetworkMeleeHitBroadcast
            {
                AttackerNetworkId = 41,
                TargetNetworkId = 41,
                SkillHash = 1001
            });

            IList pending = GetPrivateField<IList>(manager, "m_PendingHitBroadcasts");
            Assert.That(pending.Count, Is.EqualTo(1));
            object expired = pending[0];
            FieldInfo receivedTime = expired.GetType().GetField(
                "ReceivedTime",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.That(receivedTime, Is.Not.Null);
            receivedTime.SetValue(expired, Time.unscaledTime - 10f);
            pending[0] = expired;

            InvokePrivate(manager, "FlushPendingTransientBroadcasts");
            Assert.That(pending.Count, Is.Zero);

            NetworkMeleeController controller = CreateController("Melee Expired Self Target");
            int confirmations = 0;
            controller.OnHitConfirmed += _ => confirmations++;
            manager.RegisterController(41, controller);
            Assert.That(confirmations, Is.Zero);
        }

        [Test]
        public void PendingTransient_CapacityEvictsTheOldestBroadcast()
        {
            NetworkMeleeManager manager = CreateManager(false, true);
            typeof(NetworkMeleeManager).GetField(
                    "m_MaxPendingTransientBroadcasts",
                    BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(manager, 2);

            for (uint networkId = 51; networkId <= 53; networkId++)
            {
                manager.ReceiveHitBroadcast(new NetworkMeleeHitBroadcast
                {
                    AttackerNetworkId = networkId,
                    TargetNetworkId = networkId,
                    SkillHash = (int)networkId
                });
            }

            IList pending = GetPrivateField<IList>(manager, "m_PendingHitBroadcasts");
            Assert.That(pending.Count, Is.EqualTo(2));

            NetworkMeleeController evictedController = CreateController("Melee Evicted Self Target");
            int evictedConfirmations = 0;
            evictedController.OnHitConfirmed += _ => evictedConfirmations++;
            manager.RegisterController(51, evictedController);

            NetworkMeleeController retainedController = CreateController("Melee Retained Self Target");
            int retainedConfirmations = 0;
            retainedController.OnHitConfirmed += _ => retainedConfirmations++;
            manager.RegisterController(52, retainedController);

            Assert.That(evictedConfirmations, Is.Zero);
            Assert.That(retainedConfirmations, Is.EqualTo(1));
            Assert.That(pending.Count, Is.EqualTo(1));
        }

        [Test]
        public void HostOwnedHit_UsesLoopbackRequestAndSuppressesNativeHit()
        {
            NetworkMeleeManager manager = CreateManager(true, true);
            GameObject attackerObject = Track(new GameObject("Melee Host Attacker"));
            EditModeLifecycle.AddComponent<Character>(attackerObject);
            NetworkCharacter attackerCharacter = EditModeLifecycle.AddComponent<NetworkCharacter>(attackerObject);
            attackerCharacter.SetManualNetworkId(31);
            NetworkMeleeController controller = EditModeLifecycle.AddComponent<NetworkMeleeController>(attackerObject);
            controller.Initialize(true, true);
            manager.RegisterController(31, controller);

            GameObject targetObject = Track(new GameObject("Melee Host Target"));
            EditModeLifecycle.AddComponent<Character>(targetObject);
            NetworkCharacter targetCharacter = EditModeLifecycle.AddComponent<NetworkCharacter>(targetObject);
            targetCharacter.SetManualNetworkId(32);
            GameObject targetHurtbox = Track(new GameObject("Melee Host Target Hurtbox"));
            targetHurtbox.transform.SetParent(targetObject.transform, false);

            int requestCount = 0;
            NetworkMeleeHitRequest request = default;
            controller.OnHitDetected += value =>
            {
                requestCount++;
                request = value;
            };

            bool processNativeHit = controller.InterceptHit(
                targetHurtbox,
                targetObject.transform.position,
                Vector3.forward,
                null);

            Assert.That(processNativeHit, Is.False);
            Assert.That(requestCount, Is.EqualTo(1));
            Assert.That(request.ActorNetworkId, Is.EqualTo(31));
            Assert.That(request.TargetNetworkId, Is.EqualTo(32));
        }

        [Test]
        public void NonCharacterStrikeContact_IsNativeOnlyOnAuthoritativeServer()
        {
            GameObject worldObject = Track(new GameObject("Melee World Contact"));

            NetworkMeleeController client = CreateController("Melee World Client");
            client.Initialize(false, true);
            int clientRequests = 0;
            client.OnHitDetected += _ => clientRequests++;

            NetworkMeleeController server = CreateController("Melee World Server");
            server.Initialize(true, true);
            int serverRequests = 0;
            server.OnHitDetected += _ => serverRequests++;

            Assert.That(
                client.InterceptHit(worldObject, Vector3.zero, Vector3.forward, null),
                Is.False);
            Assert.That(
                server.InterceptHit(worldObject, Vector3.zero, Vector3.forward, null),
                Is.True);
            Assert.That(clientRequests, Is.Zero);
            Assert.That(serverRequests, Is.Zero);
        }

        [Test]
        public void LegacyConditionAndPatchedHook_DeduplicateTheSameStrike()
        {
            NetworkMeleeManager manager = CreateManager(false, true);
            GameObject attackerObject = Track(new GameObject("Melee Dedup Attacker"));
            EditModeLifecycle.AddComponent<Character>(attackerObject);
            NetworkCharacter attackerCharacter = EditModeLifecycle.AddComponent<NetworkCharacter>(attackerObject);
            attackerCharacter.SetManualNetworkId(33);
            NetworkMeleeController controller = EditModeLifecycle.AddComponent<NetworkMeleeController>(attackerObject);
            controller.Initialize(false, true);
            controller.OptimisticEffects = false;
            manager.RegisterController(33, controller);

            GameObject targetObject = Track(new GameObject("Melee Dedup Target"));
            EditModeLifecycle.AddComponent<Character>(targetObject);
            NetworkCharacter targetCharacter = EditModeLifecycle.AddComponent<NetworkCharacter>(targetObject);
            targetCharacter.SetManualNetworkId(34);

            int requests = 0;
            controller.OnHitDetected += _ => requests++;

            bool legacyResult = controller.InterceptHit(
                targetObject,
                targetObject.transform.position,
                Vector3.forward,
                null);
            bool patchedHookResult = controller.InterceptHit(
                targetObject,
                targetObject.transform.position,
                Vector3.forward,
                null);

            Assert.That(legacyResult, Is.False);
            Assert.That(patchedHookResult, Is.False);
            Assert.That(requests, Is.EqualTo(1));
        }

        [Test]
        public void NewAttackToken_ClearsPreviousStrikeTargetDedupeBeforeUpdate()
        {
            NetworkMeleeManager manager = CreateManager(false, true);
            GameObject attackerObject = Track(new GameObject("Melee Chained Token Attacker"));
            EditModeLifecycle.AddComponent<Character>(attackerObject);
            NetworkCharacter attackerCharacter = EditModeLifecycle.AddComponent<NetworkCharacter>(attackerObject);
            attackerCharacter.SetManualNetworkId(35);
            NetworkMeleeController controller = EditModeLifecycle.AddComponent<NetworkMeleeController>(attackerObject);
            controller.Initialize(false, true);
            manager.RegisterController(35, controller);

            GameObject targetObject = Track(new GameObject("Melee Chained Token Target"));
            EditModeLifecycle.AddComponent<Character>(targetObject);
            NetworkCharacter targetCharacter = EditModeLifecycle.AddComponent<NetworkCharacter>(targetObject);
            targetCharacter.SetManualNetworkId(36);

            Skill skill = Track(ScriptableObject.CreateInstance<Skill>());
            skill.name = "Chained Air Skill";
            int skillHash = StableHashUtility.GetStableHash(skill.name);
            const int weaponHash = 771;
            const int comboNodeId = -2012964192;
            SetPrivateField(
                controller,
                "m_LastAttackState",
                new NetworkAttackState
                {
                    SkillHash = skillHash,
                    WeaponHash = weaponHash,
                    ComboNodeId = comboNodeId,
                    Phase = (byte)MeleePhase.Strike
                });

            int requests = 0;
            controller.OnHitDetected += _ => requests++;

            uint firstToken = NetworkCorrelation.Compose(35u, 1u);
            SetPrivateField(controller, "m_CurrentLocalAttackCorrelationId", firstToken);
            SetPrivateField(controller, "m_CurrentLocalAttackSkillHash", skillHash);
            SetPrivateField(controller, "m_CurrentLocalAttackWeaponHash", weaponHash);
            SetPrivateField(controller, "m_CurrentLocalAttackComboNodeId", comboNodeId);
            controller.InterceptHit(targetObject, Vector3.zero, Vector3.forward, skill);

            // Simulate a chained attack entering Strike in Character.LateUpdate before the
            // controller's next Update observes the phase transition.
            uint secondToken = NetworkCorrelation.Compose(35u, 2u);
            SetPrivateField(controller, "m_CurrentLocalAttackCorrelationId", secondToken);
            controller.InterceptHit(targetObject, Vector3.zero, Vector3.forward, skill);

            Assert.That(requests, Is.EqualTo(2));
        }

        [Test]
        public void TrustedAttackOperation_RotatesAndMatchesItsActor()
        {
            GameObject attackerObject = Track(new GameObject("Melee Trusted Token Attacker"));
            EditModeLifecycle.AddComponent<Character>(attackerObject);
            NetworkCharacter networkCharacter = EditModeLifecycle.AddComponent<NetworkCharacter>(attackerObject);
            networkCharacter.SetManualNetworkId(37);
            NetworkMeleeController controller = EditModeLifecycle.AddComponent<NetworkMeleeController>(attackerObject);
            controller.Initialize(true, false);

            uint first = InvokePrivateResult<uint>(
                controller,
                "GetOrCreateTrustedAttackCorrelationId");
            SetPrivateField(controller, "m_CurrentTrustedAttackCorrelationId", 0u);
            uint second = InvokePrivateResult<uint>(
                controller,
                "GetOrCreateTrustedAttackCorrelationId");

            Assert.That(first, Is.Not.Zero);
            Assert.That(second, Is.Not.Zero);
            Assert.That(second, Is.Not.EqualTo(first));
            Assert.That(NetworkCorrelation.MatchesActor(first, 37u), Is.True);
            Assert.That(NetworkCorrelation.MatchesActor(second, 37u), Is.True);
        }

        [Test]
        public void DedicatedServerHit_WithoutAcceptedSkillDoesNotQueueOrCreateLease()
        {
            TestTransportBridge bridge = Track(
                new GameObject("Melee Server Bridge").AddComponent<TestTransportBridge>());
            NetworkMeleeManager manager = CreateManager(true, false);

            GameObject attackerObject = Track(new GameObject("Melee Server Attacker"));
            EditModeLifecycle.AddComponent<Character>(attackerObject);
            NetworkCharacter attackerCharacter = EditModeLifecycle.AddComponent<NetworkCharacter>(attackerObject);
            SetPrivateField(
                attackerCharacter,
                "m_ActorType",
                NetworkCharacterActorType.NPC);
            attackerCharacter.SetManualNetworkId(41);
            attackerCharacter.InitializeNetworkRole(
                isServer: true,
                isOwner: false,
                isHost: false,
                hasAuthenticatedPlayerOwner: false);
            NetworkMeleeController controller = EditModeLifecycle.AddComponent<NetworkMeleeController>(attackerObject);
            controller.Initialize(true, false);
            manager.RegisterController(41, controller);
            bridge.RegisterCharacter(attackerCharacter);

            GameObject targetObject = Track(new GameObject("Melee Server Target"));
            EditModeLifecycle.AddComponent<Character>(targetObject);
            NetworkCharacter targetCharacter = EditModeLifecycle.AddComponent<NetworkCharacter>(targetObject);
            targetCharacter.SetManualNetworkId(42);
            GameObject targetHurtbox = Track(new GameObject("Melee Server Target Hurtbox"));
            targetHurtbox.transform.SetParent(targetObject.transform, false);

            int clientRequestCount = 0;
            controller.OnHitDetected += _ => clientRequestCount++;

            bool processNativeHit = controller.InterceptHit(
                targetHurtbox,
                targetObject.transform.position,
                Vector3.forward,
                null);

            Assert.That(processNativeHit, Is.False);
            Assert.That(clientRequestCount, Is.Zero);

            IEnumerable queue = GetPrivateField<IEnumerable>(manager, "m_ServerHitQueue");
            Assert.That(queue.GetEnumerator().MoveNext(), Is.False);
            IDictionary leases = GetPrivateField<IDictionary>(
                controller,
                "m_ServerAttackLeases");
            Assert.That(leases.Count, Is.Zero,
                "A native server hit must not synthesize authority for a missing Skill operation.");
        }

        [Test]
        public void RemoteOwnedServerReplica_SuppressesWithoutQueuingTrustedDuplicate()
        {
            NetworkMeleeManager manager = CreateManager(true, false);
            TestTransportBridge bridge = Track(
                new GameObject("Melee Owner Bridge").AddComponent<TestTransportBridge>());

            GameObject attackerObject = Track(new GameObject("Melee Remote-Owned Server Replica"));
            EditModeLifecycle.AddComponent<Character>(attackerObject);
            NetworkCharacter attackerCharacter = EditModeLifecycle.AddComponent<NetworkCharacter>(attackerObject);
            attackerCharacter.SetManualNetworkId(51);
            NetworkMeleeController controller = EditModeLifecycle.AddComponent<NetworkMeleeController>(attackerObject);
            controller.Initialize(true, false);
            manager.RegisterController(51, controller);
            bridge.RegisterCharacter(attackerCharacter);
            bridge.SetCharacterOwner(51, 7);

            GameObject targetObject = Track(new GameObject("Melee Remote-Owned Target"));
            EditModeLifecycle.AddComponent<Character>(targetObject);
            NetworkCharacter targetCharacter = EditModeLifecycle.AddComponent<NetworkCharacter>(targetObject);
            targetCharacter.SetManualNetworkId(52);
            GameObject targetHurtbox = Track(new GameObject("Melee Remote-Owned Target Hurtbox"));
            targetHurtbox.transform.SetParent(targetObject.transform, false);

            bool processNativeHit = controller.InterceptHit(
                targetHurtbox,
                targetObject.transform.position,
                Vector3.forward,
                null);

            Assert.That(processNativeHit, Is.False);
            IEnumerable queue = GetPrivateField<IEnumerable>(manager, "m_ServerHitQueue");
            Assert.That(queue.GetEnumerator().MoveNext(), Is.False);
        }

        [Test]
        public void ServerReactionLoopback_RaisesCompatibilityEventWithoutGameplayReplay()
        {
            GameObject targetObject = Track(new GameObject("Melee Host Reaction Target"));
            EditModeLifecycle.AddComponent<Character>(targetObject);
            NetworkCharacter targetCharacter = EditModeLifecycle.AddComponent<NetworkCharacter>(targetObject);
            targetCharacter.SetManualNetworkId(53);
            NetworkMeleeController controller = EditModeLifecycle.AddComponent<NetworkMeleeController>(targetObject);
            controller.Initialize(true, true);

            int compatibilityEvents = 0;
            controller.OnReactionReceived += _ => compatibilityEvents++;

            controller.ReceiveReactionBroadcast(new NetworkReactionBroadcast
            {
                CharacterNetworkId = 53,
                FromNetworkId = 54,
                Direction = NetworkReactionBroadcast.CompressDirection(Vector3.up),
                DirectionY = NetworkReactionBroadcast.CompressDirectionY(Vector3.up),
                Power = NetworkReactionBroadcast.CompressPower(3f)
            });

            Assert.That(compatibilityEvents, Is.EqualTo(1));
            Assert.That(
                GetPrivateField<bool>(controller, "m_HasLastReactionBroadcast"),
                Is.False,
                "Server/host loopback must return before the reaction playback path.");
        }

        [Test]
        public void ServerSkillLoopback_RaisesCompatibilityEventWithoutGameplayReplay()
        {
            GameObject actorObject = Track(new GameObject("Melee Server Skill Actor"));
            EditModeLifecycle.AddComponent<Character>(actorObject);
            NetworkCharacter networkCharacter = EditModeLifecycle.AddComponent<NetworkCharacter>(actorObject);
            networkCharacter.SetManualNetworkId(54);
            NetworkMeleeController controller = EditModeLifecycle.AddComponent<NetworkMeleeController>(actorObject);
            controller.Initialize(true, false);

            var sentinelState = new NetworkAttackState
            {
                SkillHash = 1101,
                WeaponHash = 1102,
                ComboNodeId = 1103,
                Phase = (byte)MeleePhase.Recovery
            };
            SetPrivateField(controller, "m_LastAttackState", sentinelState);

            int compatibilityEvents = 0;
            NetworkSkillBroadcast received = default;
            controller.OnSkillExecuted += value =>
            {
                compatibilityEvents++;
                received = value;
            };

            var broadcast = new NetworkSkillBroadcast
            {
                CharacterNetworkId = 54,
                TargetNetworkId = 55,
                SkillHash = 1201,
                WeaponHash = 1202,
                ComboNodeId = 1203,
                ServerTimestamp = 12f
            };
            controller.ReceiveSkillBroadcast(broadcast);

            Assert.That(compatibilityEvents, Is.EqualTo(1));
            Assert.That(received.CharacterNetworkId, Is.EqualTo(54));
            Assert.That(received.SkillHash, Is.EqualTo(1201));
            Assert.That(
                GetPrivateField<MeleeStance>(controller, "m_MeleeStance"),
                Is.Null,
                "The test intentionally has no presentation stance; server loopback must still " +
                "raise compatibility events without attempting gameplay playback.");
            NetworkAttackState actualState = GetPrivateField<NetworkAttackState>(
                controller,
                "m_LastAttackState");
            Assert.That(actualState.SkillHash, Is.EqualTo(sentinelState.SkillHash));
            Assert.That(actualState.WeaponHash, Is.EqualTo(sentinelState.WeaponHash));
            Assert.That(actualState.ComboNodeId, Is.EqualTo(sentinelState.ComboNodeId));
            Assert.That(actualState.Phase, Is.EqualTo(sentinelState.Phase));
        }

        [Test]
        public void PatchedReactionTransition_BroadcastsImmediatelyAndPollDoesNotDuplicate()
        {
            NetworkMeleeManager manager = CreateManager(true, false);

            GameObject attackerObject = Track(new GameObject("Melee Reaction Source"));
            EditModeLifecycle.AddComponent<Character>(attackerObject);
            NetworkCharacter attackerCharacter = EditModeLifecycle.AddComponent<NetworkCharacter>(attackerObject);
            attackerCharacter.SetManualNetworkId(55);

            GameObject targetObject = Track(new GameObject("Melee Reaction Callback Target"));
            EditModeLifecycle.AddComponent<Character>(targetObject);
            NetworkCharacter targetCharacter = EditModeLifecycle.AddComponent<NetworkCharacter>(targetObject);
            targetCharacter.SetManualNetworkId(56);
            NetworkMeleeController controller = EditModeLifecycle.AddComponent<NetworkMeleeController>(targetObject);
            controller.Initialize(true, false);
            manager.RegisterController(56, controller);

            int broadcasts = 0;
            NetworkReactionBroadcast actual = default;
            manager.OnReactionBroadcast += value =>
            {
                broadcasts++;
                actual = value;
            };

            InvokePrivate(
                controller,
                "OnAuthoritativeReactionStarted",
                attackerObject,
                new ReactionInput(Vector3.up, 3f),
                null);

            Assert.That(broadcasts, Is.EqualTo(1));
            Assert.That(actual.CharacterNetworkId, Is.EqualTo(56));
            Assert.That(actual.FromNetworkId, Is.EqualTo(55));
            Assert.That(actual.GetDirection().y, Is.GreaterThan(0.9f));

            InvokePrivate(controller, "BroadcastServerReactionIfNeeded", MeleePhase.Reaction);
            Assert.That(broadcasts, Is.EqualTo(1));
        }

        [Test]
        public void OptimisticClientHit_UsesPresentationOnlyAndConsumesConfirmationOnce()
        {
            NetworkMeleeManager manager = CreateManager(false, true);

            GameObject attackerObject = Track(new GameObject("Melee Optimistic Attacker"));
            EditModeLifecycle.AddComponent<Character>(attackerObject);
            NetworkCharacter attackerCharacter = EditModeLifecycle.AddComponent<NetworkCharacter>(attackerObject);
            attackerCharacter.SetManualNetworkId(71);
            NetworkMeleeController controller = EditModeLifecycle.AddComponent<NetworkMeleeController>(attackerObject);
            controller.Initialize(false, true);
            controller.OptimisticEffects = true;
            manager.RegisterController(71, controller);

            GameObject targetObject = Track(new GameObject("Melee Optimistic Target"));
            EditModeLifecycle.AddComponent<Character>(targetObject);
            NetworkCharacter targetCharacter = EditModeLifecycle.AddComponent<NetworkCharacter>(targetObject);
            targetCharacter.SetManualNetworkId(72);
            GameObject targetHurtbox = Track(new GameObject("Melee Optimistic Target Hurtbox"));
            targetHurtbox.transform.SetParent(targetObject.transform, false);

            int presentations = 0;
            manager.OnHitPresentationRequested += context =>
            {
                presentations++;
                context.Handled = true;
            };

            bool processNativeHit = controller.InterceptHit(
                targetHurtbox,
                targetObject.transform.position,
                Vector3.up,
                null);

            Assert.That(processNativeHit, Is.False);
            Assert.That(presentations, Is.EqualTo(1));

            manager.ReceiveHitBroadcast(new NetworkMeleeHitBroadcast
            {
                AttackerNetworkId = 71,
                TargetNetworkId = 72,
                HitPoint = targetObject.transform.position,
                StrikeDirection = Vector3.up,
                SkillHash = 0,
                BlockResult = (byte)NetworkBlockResult.None
            });

            Assert.That(presentations, Is.EqualTo(1));
        }

        [Test]
        public void DamageHandler_DoesNotSuppressIndependentReactionOverride()
        {
            NetworkMeleeManager manager = CreateManager(true, false);
            int damageCalls = 0;
            int reactionCalls = 0;
            manager.TryApplyDamageFunc = (_, _) =>
            {
                damageCalls++;
                return true;
            };
            manager.TryApplyAuthoritativeReactionFunc = _ =>
            {
                reactionCalls++;
                return true;
            };

            var request = new NetworkMeleeHitRequest
            {
                ActorNetworkId = 61,
                AttackerNetworkId = 61,
                TargetNetworkId = 62,
                SkillHash = 9001
            };
            var context = new NetworkMeleeReactionContext(
                request,
                NetworkBlockResult.None,
                10f,
                null,
                null,
                null,
                new GameCreator.Runtime.Characters.ReactionInput(Vector3.up, 4f));

            bool damageHandled = InvokePrivateResult<bool>(
                manager,
                "ApplyDamageOnServer",
                request,
                10f);
            bool reactionHandled = InvokePrivateResult<bool>(
                manager,
                "ApplyAuthoritativeReactionOnServer",
                context,
                null);

            Assert.That(damageHandled, Is.True);
            Assert.That(reactionHandled, Is.True);
            Assert.That(damageCalls, Is.EqualTo(1));
            Assert.That(reactionCalls, Is.EqualTo(1));
        }

        [Test]
        public void HitValidation_MissingAuthoredSkillFailsClosedBeforeGameplay()
        {
            GameObject attackerObject = Track(new GameObject("Melee Missing Skill Attacker"));
            EditModeLifecycle.AddComponent<Character>(attackerObject);
            NetworkCharacter networkCharacter = EditModeLifecycle.AddComponent<NetworkCharacter>(attackerObject);
            networkCharacter.SetManualNetworkId(79);
            NetworkMeleeController controller = EditModeLifecycle.AddComponent<NetworkMeleeController>(attackerObject);
            controller.Initialize(true, false);

            NetworkMeleeHitResponse response = controller.ProcessHitRequest(
                new NetworkMeleeHitRequest
                {
                    RequestId = 3,
                    ActorNetworkId = 79,
                    AttackerNetworkId = 79,
                    TargetNetworkId = 80,
                    SkillHash = 0,
                    WeaponHash = 0,
                    AttackPhase = (byte)MeleePhase.Strike
                },
                clientNetworkId: 1);

            Assert.That(response.Validated, Is.False);
            Assert.That(response.RejectionReason, Is.EqualTo(MeleeHitRejectionReason.SkillMismatch));
        }

        [Test]
        public void AttackAuthorization_MatchingTokenSurvivesServerPhaseExit()
        {
            NetworkMeleeController controller = CreateController("Melee Attack Lease");
            controller.Initialize(true, false);

            var skillRequest = new NetworkSkillRequest
            {
                ActorNetworkId = 81,
                CorrelationId = NetworkCorrelation.Compose(81u, 1u),
                SkillHash = 101,
                WeaponHash = 202,
                ComboNodeId = unchecked((int)0x89ABCDEF)
            };
            InvokePrivate(controller, "RecordAuthoritativeAttackLease", skillRequest, 10f);

            var hitRequest = new NetworkMeleeHitRequest
            {
                ActorNetworkId = 81,
                AttackerNetworkId = 81,
                TargetNetworkId = 82,
                AttackCorrelationId = skillRequest.CorrelationId,
                SkillHash = skillRequest.SkillHash,
                WeaponHash = skillRequest.WeaponHash,
                ComboNodeId = skillRequest.ComboNodeId,
                AttackPhase = (byte)MeleePhase.Strike
            };

            (string status, MeleeHitRejectionReason reason) = EvaluateAttackAuthorization(
                controller,
                hitRequest,
                10.5f,
                false);

            Assert.That(status, Is.EqualTo("Authorized"));
            Assert.That(reason, Is.EqualTo(MeleeHitRejectionReason.None));
        }

        [Test]
        public void ComboContinuation_AfterComboWindowAllowsFreshInOrderRootWhileHitLeaseRemainsValid()
        {
            NetworkMeleeController controller = CreateController("Melee Combo Lease Boundary");
            controller.Initialize(true, false);

            MeleeWeapon weapon = CreateComboWeapon(
                out ComboTree comboTree,
                out Skill previousSkill);
            int previousComboId = comboTree.AddToRoot(
                CreateComboItem(previousSkill, MeleeExecute.AnyTime));
            Skill freshRootSkill = Track(ScriptableObject.CreateInstance<Skill>());
            freshRootSkill.name = "Fresh In-Order Air Root";
            int freshRootComboId = comboTree.AddToRoot(
                CreateComboItem(freshRootSkill, MeleeExecute.InOrder));

            const uint actorNetworkId = 83;
            const int weaponHash = 204;
            var previousRequest = new NetworkSkillRequest
            {
                ActorNetworkId = actorNetworkId,
                CorrelationId = NetworkCorrelation.Compose(actorNetworkId, 1u),
                SkillHash = StableHashUtility.GetStableHash(previousSkill.name),
                WeaponHash = weaponHash,
                ComboNodeId = previousComboId,
                PreviousComboNodeId = ComboTree.NODE_INVALID,
                ClientTimestamp = 10f,
                InputKey = (byte)MeleeKey.A
            };
            InvokePrivate(controller, "RecordAuthoritativeAttackLease", previousRequest, 10f);
            SetAttackLeaseWindows(
                controller,
                previousRequest.CorrelationId,
                comboActiveUntil: 10.5f,
                hitValidUntil: 11.25f);

            var freshRootRequest = new NetworkSkillRequest
            {
                ActorNetworkId = actorNetworkId,
                CorrelationId = NetworkCorrelation.Compose(actorNetworkId, 2u),
                SkillHash = StableHashUtility.GetStableHash(freshRootSkill.name),
                WeaponHash = weaponHash,
                ComboNodeId = freshRootComboId,
                PreviousComboNodeId = ComboTree.NODE_INVALID,
                ClientTimestamp = 10.75f,
                InputKey = (byte)MeleeKey.A
            };

            bool continuationAllowed = InvokePrivateResult<bool>(
                controller,
                "IsAuthorizedServerComboContinuation",
                freshRootRequest,
                weapon,
                freshRootSkill,
                10.75f);
            var previousHit = new NetworkMeleeHitRequest
            {
                ActorNetworkId = actorNetworkId,
                AttackerNetworkId = actorNetworkId,
                TargetNetworkId = 84,
                AttackCorrelationId = previousRequest.CorrelationId,
                SkillHash = previousRequest.SkillHash,
                WeaponHash = previousRequest.WeaponHash,
                ComboNodeId = previousRequest.ComboNodeId,
                AttackPhase = (byte)MeleePhase.Strike
            };

            Assert.That(
                continuationAllowed,
                Is.True,
                "An expired combo window must not turn the hit-packet grace period into a combo lock.");
            Assert.That(
                EvaluateAttackAuthorization(controller, previousHit, 10.75f, false).status,
                Is.EqualTo("Authorized"),
                "The previous attack's dependent hit must remain valid throughout its separate hit grace window.");
        }

        [Test]
        public void ComboContinuation_NoPriorLeaseDoesNotAuthorizeFreshRootBusyBypass()
        {
            NetworkMeleeController controller = CreateController("Melee No-Lease Fresh Root");
            controller.Initialize(true, false);

            MeleeWeapon weapon = CreateComboWeapon(
                out ComboTree comboTree,
                out _);
            Skill freshRootSkill = Track(ScriptableObject.CreateInstance<Skill>());
            freshRootSkill.name = "No-Lease Fresh Root";
            int freshRootComboId = comboTree.AddToRoot(
                CreateComboItem(freshRootSkill, MeleeExecute.InOrder));

            bool continuationAllowed = IsComboContinuationAllowed(
                controller,
                weapon,
                freshRootSkill,
                actorNetworkId: 84,
                weaponHash: 205,
                comboNodeId: freshRootComboId,
                previousComboNodeId: ComboTree.NODE_INVALID,
                now: 12f);

            Assert.That(
                continuationAllowed,
                Is.False,
                "A root with no prior authoritative lease is an initial attack, not a combo " +
                "continuation that may bypass an unrelated Busy state.");
        }

        [Test]
        public void SkillRateLimit_InitializationUsesUnboundedFirstRequestSentinel()
        {
            NetworkMeleeController controller = CreateController("Melee First Skill Rate Limit");

            Assert.That(
                GetPrivateField<float>(controller, "m_LastValidatedSkillRequestTime"),
                Is.EqualTo(float.NegativeInfinity),
                "A newly created controller must not rate-limit its first request near time zero.");

            SetPrivateField(controller, "m_LastValidatedSkillRequestTime", 10f);
            controller.Initialize(true, true);

            float resetValue = GetPrivateField<float>(
                controller,
                "m_LastValidatedSkillRequestTime");
            Assert.That(
                resetValue,
                Is.EqualTo(float.NegativeInfinity),
                "Role initialization must reset rate limiting so the first request of the new " +
                "network lifecycle is accepted immediately.");
            Assert.That(0f - resetValue, Is.GreaterThanOrEqualTo(0.05f));
        }

        [Test]
        public void SkillRejection_RecordsCurrentIdentityButIgnoresUnrelatedStaleResponse()
        {
            GameObject actorObject = Track(new GameObject("Melee Rejection Identity Actor"));
            EditModeLifecycle.AddComponent<Character>(actorObject);
            NetworkCharacter networkCharacter = EditModeLifecycle.AddComponent<NetworkCharacter>(actorObject);
            networkCharacter.SetManualNetworkId(86);
            NetworkMeleeController controller = EditModeLifecycle.AddComponent<NetworkMeleeController>(actorObject);
            controller.Initialize(true, true);

            uint rejectedCorrelation = NetworkCorrelation.Compose(86u, 1u);
            SetPrivateField(controller, "m_CurrentLocalAttackCorrelationId", rejectedCorrelation);
            SetPrivateField(controller, "m_CurrentLocalAttackSkillHash", 1301);
            SetPrivateField(controller, "m_CurrentLocalAttackWeaponHash", 1302);
            SetPrivateField(controller, "m_CurrentLocalAttackComboNodeId", 1303);

            controller.ReceiveSkillResponse(new NetworkSkillResponse
            {
                RequestId = 1,
                ActorNetworkId = 86,
                CorrelationId = rejectedCorrelation,
                Validated = false,
                RejectionReason = SkillRejectionReason.CharacterBusy,
                ComboNodeId = 1303
            });

            Assert.That(
                GetPrivateField<uint>(controller, "m_LastRejectedAttackCorrelationId"),
                Is.EqualTo(rejectedCorrelation));
            Assert.That(
                GetPrivateField<int>(controller, "m_LastRejectedAttackSkillHash"),
                Is.EqualTo(1301));
            Assert.That(
                GetPrivateField<int>(controller, "m_LastRejectedAttackWeaponHash"),
                Is.EqualTo(1302));
            Assert.That(
                GetPrivateField<int>(controller, "m_LastRejectedAttackComboNodeId"),
                Is.EqualTo(1303));
            Assert.That(
                GetPrivateField<SkillRejectionReason>(controller, "m_LastRejectedAttackReason"),
                Is.EqualTo(SkillRejectionReason.CharacterBusy));
            Assert.That(
                GetPrivateField<uint>(controller, "m_CurrentLocalAttackCorrelationId"),
                Is.Zero,
                "The rejection for the exact current operation must clear that operation.");

            uint currentCorrelation = NetworkCorrelation.Compose(86u, 2u);
            SetPrivateField(controller, "m_CurrentLocalAttackCorrelationId", currentCorrelation);
            SetPrivateField(controller, "m_CurrentLocalAttackSkillHash", 1401);
            SetPrivateField(controller, "m_CurrentLocalAttackWeaponHash", 1402);
            SetPrivateField(controller, "m_CurrentLocalAttackComboNodeId", 1403);

            controller.ReceiveSkillResponse(new NetworkSkillResponse
            {
                RequestId = 3,
                ActorNetworkId = 86,
                CorrelationId = NetworkCorrelation.Compose(86u, 3u),
                Validated = false,
                RejectionReason = SkillRejectionReason.InvalidComboTransition,
                ComboNodeId = 1503
            });

            Assert.That(
                GetPrivateField<uint>(controller, "m_CurrentLocalAttackCorrelationId"),
                Is.EqualTo(currentCorrelation),
                "A stale rejection must not cancel the unrelated current operation.");
            Assert.That(
                GetPrivateField<uint>(controller, "m_LastRejectedAttackCorrelationId"),
                Is.EqualTo(rejectedCorrelation),
                "A stale/unknown response must not be attributed to the active attack.");
            Assert.That(
                GetPrivateField<int>(controller, "m_LastRejectedAttackSkillHash"),
                Is.EqualTo(1301));
            Assert.That(
                GetPrivateField<SkillRejectionReason>(controller, "m_LastRejectedAttackReason"),
                Is.EqualTo(SkillRejectionReason.CharacterBusy));
        }

        [Test]
        public void ComboContinuation_DuringComboWindowAllowsOnlyChildOrAnyTimeRoot()
        {
            NetworkMeleeController controller = CreateController("Melee Active Combo Lease");
            controller.Initialize(true, false);

            MeleeWeapon weapon = CreateComboWeapon(
                out ComboTree comboTree,
                out Skill previousSkill);
            int previousComboId = comboTree.AddToRoot(
                CreateComboItem(previousSkill, MeleeExecute.AnyTime));

            Skill childSkill = Track(ScriptableObject.CreateInstance<Skill>());
            childSkill.name = "Ordered Air Combo Child";
            int childComboId = comboTree.AddChild(
                CreateComboItem(childSkill, MeleeExecute.InOrder),
                previousComboId);

            Skill anyTimeRootSkill = Track(ScriptableObject.CreateInstance<Skill>());
            anyTimeRootSkill.name = "Any-Time Air Root";
            int anyTimeRootComboId = comboTree.AddToRoot(
                CreateComboItem(anyTimeRootSkill, MeleeExecute.AnyTime));

            Skill inOrderRootSkill = Track(ScriptableObject.CreateInstance<Skill>());
            inOrderRootSkill.name = "Premature In-Order Air Root";
            int inOrderRootComboId = comboTree.AddToRoot(
                CreateComboItem(inOrderRootSkill, MeleeExecute.InOrder));

            const uint actorNetworkId = 85;
            const int weaponHash = 206;
            var previousRequest = new NetworkSkillRequest
            {
                ActorNetworkId = actorNetworkId,
                CorrelationId = NetworkCorrelation.Compose(actorNetworkId, 1u),
                SkillHash = StableHashUtility.GetStableHash(previousSkill.name),
                WeaponHash = weaponHash,
                ComboNodeId = previousComboId,
                PreviousComboNodeId = ComboTree.NODE_INVALID,
                ClientTimestamp = 20f,
                InputKey = (byte)MeleeKey.A
            };
            InvokePrivate(controller, "RecordAuthoritativeAttackLease", previousRequest, 20f);
            SetAttackLeaseWindows(
                controller,
                previousRequest.CorrelationId,
                comboActiveUntil: 20.5f,
                hitValidUntil: 21.25f);

            Assert.That(
                IsComboContinuationAllowed(
                    controller,
                    weapon,
                    childSkill,
                    actorNetworkId,
                    weaponHash,
                    childComboId,
                    previousComboId,
                    20.25f),
                Is.True,
                "A direct child is the normal in-order continuation while the prior combo is active.");
            Assert.That(
                IsComboContinuationAllowed(
                    controller,
                    weapon,
                    childSkill,
                    actorNetworkId,
                    weaponHash,
                    childComboId,
                    ComboTree.NODE_INVALID,
                    20.25f),
                Is.False,
                "A client cannot claim an active child transition without naming its exact prior combo node.");
            Assert.That(
                IsComboContinuationAllowed(
                    controller,
                    weapon,
                    anyTimeRootSkill,
                    actorNetworkId,
                    weaponHash,
                    anyTimeRootComboId,
                    previousComboId,
                    20.25f),
                Is.True,
                "An AnyTime root may interrupt an active combo.");
            Assert.That(
                IsComboContinuationAllowed(
                    controller,
                    weapon,
                    inOrderRootSkill,
                    actorNetworkId,
                    weaponHash,
                    inOrderRootComboId,
                    previousComboId,
                    20.25f),
                Is.False,
                "A separate InOrder root is not a legal interrupt while the prior combo is active.");
        }

        [Test]
        public void ComboContinuation_OverlappingLeasesUsesNewestAcceptedPredecessor()
        {
            NetworkMeleeController controller = CreateController("Melee Overlapping Combo Leases");
            controller.Initialize(true, false);

            MeleeWeapon weapon = CreateComboWeapon(
                out ComboTree comboTree,
                out Skill olderSkill);
            int olderComboId = comboTree.AddToRoot(
                CreateComboItem(olderSkill, MeleeExecute.AnyTime));
            Skill olderChildSkill = Track(ScriptableObject.CreateInstance<Skill>());
            olderChildSkill.name = "Obsolete Combo Child";
            int olderChildComboId = comboTree.AddChild(
                CreateComboItem(olderChildSkill, MeleeExecute.InOrder),
                olderComboId);

            Skill newestSkill = Track(ScriptableObject.CreateInstance<Skill>());
            newestSkill.name = "Newest Accepted Combo";
            int newestComboId = comboTree.AddToRoot(
                CreateComboItem(newestSkill, MeleeExecute.AnyTime));
            Skill newestChildSkill = Track(ScriptableObject.CreateInstance<Skill>());
            newestChildSkill.name = "Newest Combo Child";
            int newestChildComboId = comboTree.AddChild(
                CreateComboItem(newestChildSkill, MeleeExecute.InOrder),
                newestComboId);

            const uint actorNetworkId = 87;
            const int weaponHash = 208;
            var olderRequest = new NetworkSkillRequest
            {
                ActorNetworkId = actorNetworkId,
                CorrelationId = NetworkCorrelation.Compose(actorNetworkId, 1u),
                ClientTimestamp = 30f,
                SkillHash = StableHashUtility.GetStableHash(olderSkill.name),
                WeaponHash = weaponHash,
                ComboNodeId = olderComboId,
                PreviousComboNodeId = ComboTree.NODE_INVALID,
                InputKey = (byte)MeleeKey.A
            };
            InvokePrivate(controller, "RecordAuthoritativeAttackLease", olderRequest, 30f);
            SetAttackLeaseWindows(
                controller,
                olderRequest.CorrelationId,
                comboActiveUntil: 31f,
                hitValidUntil: 31.75f);

            var newestRequest = new NetworkSkillRequest
            {
                ActorNetworkId = actorNetworkId,
                CorrelationId = NetworkCorrelation.Compose(actorNetworkId, 2u),
                ClientTimestamp = 30.1f,
                SkillHash = StableHashUtility.GetStableHash(newestSkill.name),
                WeaponHash = weaponHash,
                ComboNodeId = newestComboId,
                PreviousComboNodeId = olderComboId,
                InputKey = (byte)MeleeKey.A
            };
            InvokePrivate(controller, "RecordAuthoritativeAttackLease", newestRequest, 30.1f);
            SetAttackLeaseWindows(
                controller,
                newestRequest.CorrelationId,
                comboActiveUntil: 31f,
                hitValidUntil: 31.75f);

            Assert.That(
                IsComboContinuationAllowed(
                    controller,
                    weapon,
                    olderChildSkill,
                    actorNetworkId,
                    weaponHash,
                    olderChildComboId,
                    olderComboId,
                    30.25f),
                Is.False,
                "An older still-active lease cannot roll the combo state back past a newer accepted operation.");
            Assert.That(
                IsComboContinuationAllowed(
                    controller,
                    weapon,
                    newestChildSkill,
                    actorNetworkId,
                    weaponHash,
                    newestChildComboId,
                    newestComboId,
                    30.25f),
                Is.True,
                "The newest accepted active combo remains the only valid predecessor.");
        }

        [Test]
        public void ComboContinuation_EqualAcceptedAtUsesLaterMonotonicAcceptVersion()
        {
            NetworkMeleeController controller = CreateController("Melee Equal-Time Combo Leases");
            controller.Initialize(true, false);

            MeleeWeapon weapon = CreateComboWeapon(
                out ComboTree comboTree,
                out Skill olderSkill);
            int olderComboId = comboTree.AddToRoot(
                CreateComboItem(olderSkill, MeleeExecute.AnyTime));
            Skill olderChildSkill = Track(ScriptableObject.CreateInstance<Skill>());
            olderChildSkill.name = "Equal-Time Obsolete Child";
            int olderChildComboId = comboTree.AddChild(
                CreateComboItem(olderChildSkill, MeleeExecute.InOrder),
                olderComboId);

            Skill laterSkill = Track(ScriptableObject.CreateInstance<Skill>());
            laterSkill.name = "Equal-Time Later Accepted Combo";
            int laterComboId = comboTree.AddToRoot(
                CreateComboItem(laterSkill, MeleeExecute.AnyTime));
            Skill laterChildSkill = Track(ScriptableObject.CreateInstance<Skill>());
            laterChildSkill.name = "Equal-Time Current Child";
            int laterChildComboId = comboTree.AddChild(
                CreateComboItem(laterChildSkill, MeleeExecute.InOrder),
                laterComboId);

            const uint actorNetworkId = 88;
            const int weaponHash = 209;
            const float acceptedAt = 35f;
            var olderRequest = new NetworkSkillRequest
            {
                ActorNetworkId = actorNetworkId,
                CorrelationId = NetworkCorrelation.Compose(actorNetworkId, 1u),
                ClientTimestamp = acceptedAt,
                SkillHash = StableHashUtility.GetStableHash(olderSkill.name),
                WeaponHash = weaponHash,
                ComboNodeId = olderComboId,
                PreviousComboNodeId = ComboTree.NODE_INVALID,
                InputKey = (byte)MeleeKey.A
            };
            InvokePrivate(controller, "RecordAuthoritativeAttackLease", olderRequest, acceptedAt);
            SetAttackLeaseWindows(
                controller,
                olderRequest.CorrelationId,
                comboActiveUntil: 36f,
                hitValidUntil: 36.75f);

            var laterRequest = new NetworkSkillRequest
            {
                ActorNetworkId = actorNetworkId,
                CorrelationId = NetworkCorrelation.Compose(actorNetworkId, 2u),
                ClientTimestamp = acceptedAt,
                SkillHash = StableHashUtility.GetStableHash(laterSkill.name),
                WeaponHash = weaponHash,
                ComboNodeId = laterComboId,
                PreviousComboNodeId = olderComboId,
                InputKey = (byte)MeleeKey.A
            };
            InvokePrivate(controller, "RecordAuthoritativeAttackLease", laterRequest, acceptedAt);
            SetAttackLeaseWindows(
                controller,
                laterRequest.CorrelationId,
                comboActiveUntil: 36f,
                hitValidUntil: 36.75f);

            IDictionary leases = GetPrivateField<IDictionary>(
                controller,
                "m_ServerAttackLeases");
            object olderLease = leases[olderRequest.CorrelationId];
            object laterLease = leases[laterRequest.CorrelationId];
            Assert.That(GetPrivateField<float>(olderLease, "AcceptedAt"), Is.EqualTo(acceptedAt));
            Assert.That(GetPrivateField<float>(laterLease, "AcceptedAt"), Is.EqualTo(acceptedAt));
            Assert.That(
                GetPrivateField<ulong>(laterLease, "AcceptVersion"),
                Is.GreaterThan(GetPrivateField<ulong>(olderLease, "AcceptVersion")));

            Assert.That(
                IsComboContinuationAllowed(
                    controller,
                    weapon,
                    olderChildSkill,
                    actorNetworkId,
                    weaponHash,
                    olderChildComboId,
                    olderComboId,
                    acceptedAt + 0.1f),
                Is.False,
                "Equal floating-point timestamps must not let the older lease win iteration order.");
            Assert.That(
                IsComboContinuationAllowed(
                    controller,
                    weapon,
                    laterChildSkill,
                    actorNetworkId,
                    weaponHash,
                    laterChildComboId,
                    laterComboId,
                    acceptedAt + 0.1f),
                Is.True,
                "The later monotonic acceptance version is the authoritative predecessor.");
        }

        [Test]
        public void ComboContinuation_ExpiredNewestLeaseDoesNotResurrectOlderActiveLease()
        {
            NetworkMeleeController controller = CreateController("Melee Superseded Combo Lease");
            controller.Initialize(true, false);

            MeleeWeapon weapon = CreateComboWeapon(
                out ComboTree comboTree,
                out Skill olderSkill);
            int olderComboId = comboTree.AddToRoot(
                CreateComboItem(olderSkill, MeleeExecute.AnyTime));
            Skill olderChildSkill = Track(ScriptableObject.CreateInstance<Skill>());
            olderChildSkill.name = "Superseded Older Combo Child";
            int olderChildComboId = comboTree.AddChild(
                CreateComboItem(olderChildSkill, MeleeExecute.InOrder),
                olderComboId);

            Skill newestSkill = Track(ScriptableObject.CreateInstance<Skill>());
            newestSkill.name = "Short Newest Combo";
            int newestComboId = comboTree.AddToRoot(
                CreateComboItem(newestSkill, MeleeExecute.AnyTime));

            Skill freshRootSkill = Track(ScriptableObject.CreateInstance<Skill>());
            freshRootSkill.name = "Fresh Root After Newest Ends";
            int freshRootComboId = comboTree.AddToRoot(
                CreateComboItem(freshRootSkill, MeleeExecute.InOrder));

            const uint actorNetworkId = 89;
            const int weaponHash = 210;
            var olderRequest = new NetworkSkillRequest
            {
                ActorNetworkId = actorNetworkId,
                CorrelationId = NetworkCorrelation.Compose(actorNetworkId, 1u),
                ClientTimestamp = 40f,
                SkillHash = StableHashUtility.GetStableHash(olderSkill.name),
                WeaponHash = weaponHash,
                ComboNodeId = olderComboId,
                PreviousComboNodeId = ComboTree.NODE_INVALID,
                InputKey = (byte)MeleeKey.A
            };
            InvokePrivate(controller, "RecordAuthoritativeAttackLease", olderRequest, 40f);
            SetAttackLeaseWindows(
                controller,
                olderRequest.CorrelationId,
                comboActiveUntil: 41f,
                hitValidUntil: 41.75f);

            var newestRequest = new NetworkSkillRequest
            {
                ActorNetworkId = actorNetworkId,
                CorrelationId = NetworkCorrelation.Compose(actorNetworkId, 2u),
                ClientTimestamp = 40.1f,
                SkillHash = StableHashUtility.GetStableHash(newestSkill.name),
                WeaponHash = weaponHash,
                ComboNodeId = newestComboId,
                PreviousComboNodeId = olderComboId,
                InputKey = (byte)MeleeKey.A
            };
            InvokePrivate(controller, "RecordAuthoritativeAttackLease", newestRequest, 40.1f);
            SetAttackLeaseWindows(
                controller,
                newestRequest.CorrelationId,
                comboActiveUntil: 40.2f,
                hitValidUntil: 41.75f);

            Assert.That(
                IsComboContinuationAllowed(
                    controller,
                    weapon,
                    olderChildSkill,
                    actorNetworkId,
                    weaponHash,
                    olderChildComboId,
                    olderComboId,
                    40.3f),
                Is.False,
                "An older long-running lease stays superseded after the newest combo window ends.");
            Assert.That(
                IsComboContinuationAllowed(
                    controller,
                    weapon,
                    freshRootSkill,
                    actorNetworkId,
                    weaponHash,
                    freshRootComboId,
                    ComboTree.NODE_INVALID,
                    40.3f),
                Is.True,
                "Once the newest accepted combo ends, GC2 may begin a fresh InOrder root.");
        }

        [Test]
        public void AttackAuthorization_DeduplicatesTargetButAllowsMultiTargetAndNextAttack()
        {
            NetworkMeleeController controller = CreateController("Melee Attack Lease Dedupe");
            controller.Initialize(true, false);

            var skillRequest = new NetworkSkillRequest
            {
                ActorNetworkId = 91,
                CorrelationId = NetworkCorrelation.Compose(91u, 1u),
                SkillHash = 303,
                WeaponHash = 404,
                ComboNodeId = -2012964192
            };
            InvokePrivate(controller, "RecordAuthoritativeAttackLease", skillRequest, 20f);

            var hitRequest = new NetworkMeleeHitRequest
            {
                ActorNetworkId = 91,
                AttackerNetworkId = 91,
                TargetNetworkId = 92,
                AttackCorrelationId = skillRequest.CorrelationId,
                SkillHash = skillRequest.SkillHash,
                WeaponHash = skillRequest.WeaponHash,
                ComboNodeId = skillRequest.ComboNodeId,
                AttackPhase = (byte)MeleePhase.Strike
            };

            Assert.That(
                EvaluateAttackAuthorization(controller, hitRequest, 20.1f, true).status,
                Is.EqualTo("Authorized"));
            (string duplicateStatus, MeleeHitRejectionReason duplicateReason) =
                EvaluateAttackAuthorization(controller, hitRequest, 20.2f, true);
            Assert.That(duplicateStatus, Is.EqualTo("Rejected"));
            Assert.That(duplicateReason, Is.EqualTo(MeleeHitRejectionReason.AlreadyHit));

            hitRequest.TargetNetworkId = 93;
            Assert.That(
                EvaluateAttackAuthorization(controller, hitRequest, 20.2f, true).status,
                Is.EqualTo("Authorized"));

            skillRequest.CorrelationId = NetworkCorrelation.Compose(91u, 2u);
            InvokePrivate(controller, "RecordAuthoritativeAttackLease", skillRequest, 20.3f);
            hitRequest.TargetNetworkId = 92;
            hitRequest.AttackCorrelationId = skillRequest.CorrelationId;
            Assert.That(
                EvaluateAttackAuthorization(controller, hitRequest, 20.4f, true).status,
                Is.EqualTo("Authorized"));
        }

        [Test]
        public void AttackAuthorization_UnknownTokenDefersButZeroAndExpiredReject()
        {
            NetworkMeleeController controller = CreateController("Melee Attack Lease Ordering");
            controller.Initialize(true, false);

            var hitRequest = new NetworkMeleeHitRequest
            {
                ActorNetworkId = 101,
                AttackerNetworkId = 101,
                TargetNetworkId = 102,
                AttackCorrelationId = NetworkCorrelation.Compose(101u, 1u),
                SkillHash = 505,
                WeaponHash = 606,
                ComboNodeId = 707,
                AttackPhase = (byte)MeleePhase.Strike
            };

            Assert.That(
                EvaluateAttackAuthorization(controller, hitRequest, 30f, false).status,
                Is.EqualTo("Pending"));

            hitRequest.AttackCorrelationId = 0;
            (string zeroStatus, MeleeHitRejectionReason zeroReason) =
                EvaluateAttackAuthorization(controller, hitRequest, 30f, false);
            Assert.That(zeroStatus, Is.EqualTo("Rejected"));
            Assert.That(zeroReason, Is.EqualTo(MeleeHitRejectionReason.CheatSuspected));

            uint malformedToken = hitRequest.AttackCorrelationId =
                NetworkCorrelation.Compose(999u, 2u);
            while (NetworkCorrelation.MatchesActor(malformedToken, 101u))
            {
                malformedToken ^= 1u << 16;
            }
            hitRequest.AttackCorrelationId = malformedToken;
            (string malformedStatus, MeleeHitRejectionReason malformedReason) =
                EvaluateAttackAuthorization(controller, hitRequest, 30f, false);
            Assert.That(malformedStatus, Is.EqualTo("Rejected"));
            Assert.That(malformedReason, Is.EqualTo(MeleeHitRejectionReason.CheatSuspected));

            var skillRequest = new NetworkSkillRequest
            {
                ActorNetworkId = 101,
                CorrelationId = NetworkCorrelation.Compose(101u, 3u),
                SkillHash = 505,
                WeaponHash = 606,
                ComboNodeId = 707
            };
            InvokePrivate(controller, "RecordAuthoritativeAttackLease", skillRequest, 30f);
            hitRequest.AttackCorrelationId = skillRequest.CorrelationId;
            Assert.That(
                EvaluateAttackAuthorization(controller, hitRequest, 31.6f, false).status,
                Is.EqualTo("Rejected"));
        }

        [TestCase(NetworkBlockResult.Blocked)]
        [TestCase(NetworkBlockResult.Parried)]
        public void FullyDefendedHit_DoesNotInvokeReactionOverride(NetworkBlockResult blockResult)
        {
            NetworkMeleeManager manager = CreateManager(true, false);
            int reactionCalls = 0;
            manager.TryApplyAuthoritativeReactionFunc = _ =>
            {
                reactionCalls++;
                return true;
            };

            var request = new NetworkMeleeHitRequest
            {
                ActorNetworkId = 81,
                AttackerNetworkId = 81,
                TargetNetworkId = 82
            };
            var context = new NetworkMeleeReactionContext(
                request,
                blockResult,
                0f,
                null,
                null,
                null,
                new GameCreator.Runtime.Characters.ReactionInput(Vector3.forward, 1f));

            bool handled = InvokePrivateResult<bool>(
                manager,
                "ApplyAuthoritativeReactionOnServer",
                context,
                null);

            Assert.That(handled, Is.False);
            Assert.That(reactionCalls, Is.Zero);
        }

        [TestCase(NetworkBlockResult.None)]
        [TestCase(NetworkBlockResult.BlockBroken)]
        public void UndefendedOrBrokenBlockHit_InvokesReactionOverride(NetworkBlockResult blockResult)
        {
            NetworkMeleeManager manager = CreateManager(true, false);
            int reactionCalls = 0;
            manager.TryApplyAuthoritativeReactionFunc = _ =>
            {
                reactionCalls++;
                return true;
            };

            var request = new NetworkMeleeHitRequest
            {
                ActorNetworkId = 91,
                AttackerNetworkId = 91,
                TargetNetworkId = 92
            };
            var context = new NetworkMeleeReactionContext(
                request,
                blockResult,
                5f,
                null,
                null,
                null,
                new GameCreator.Runtime.Characters.ReactionInput(Vector3.up, 3f));

            bool handled = InvokePrivateResult<bool>(
                manager,
                "ApplyAuthoritativeReactionOnServer",
                context,
                null);

            Assert.That(handled, Is.True);
            Assert.That(reactionCalls, Is.EqualTo(1));
        }

        [Test]
        public void WeaponStateEvent_PreservesLegacyAndIncludesSender()
        {
            NetworkMeleeController controller = CreateController("Melee Sender Event");
            var expected = new NetworkMeleeWeaponState { WeaponHash = 17, ShieldFlags = 1 };

            int legacyCount = 0;
            int senderAwareCount = 0;
            NetworkMeleeController actualSender = null;
            controller.OnWeaponStateChanged += _ => legacyCount++;
            controller.OnWeaponStateChangedWithSender += (sender, _) =>
            {
                senderAwareCount++;
                actualSender = sender;
            };

            InvokePrivate(controller, "RaiseWeaponStateChanged", expected);

            Assert.That(legacyCount, Is.EqualTo(1));
            Assert.That(senderAwareCount, Is.EqualTo(1));
            Assert.That(actualSender, Is.SameAs(controller));
        }

        [Test]
        public void RemoteWeaponApplyVersion_ConvergesToNewestSynchronousState()
        {
            GameObject controllerObject = Track(new GameObject("Melee Version Test"));
            EditModeLifecycle.AddComponent<Character>(controllerObject);
            NetworkMeleeController controller = EditModeLifecycle.AddComponent<NetworkMeleeController>(controllerObject);
            controller.Initialize(false, false);

            controller.ApplyRemoteWeaponState(
                new NetworkMeleeWeaponState { WeaponHash = 0, ShieldFlags = 1 },
                null);
            controller.ApplyRemoteWeaponState(
                new NetworkMeleeWeaponState { WeaponHash = 0, ShieldFlags = 4 },
                null);

            uint requested = GetPrivateField<uint>(controller, "m_RemoteWeaponApplyVersion");
            uint applied = GetPrivateField<uint>(controller, "m_AppliedRemoteWeaponVersion");
            NetworkMeleeWeaponState state = GetPrivateField<NetworkMeleeWeaponState>(
                controller,
                "m_LastWeaponState");
            Assert.That(requested, Is.EqualTo(2));
            Assert.That(applied, Is.EqualTo(requested));
            Assert.That(state.ShieldFlags, Is.EqualTo(4));
        }

        private NetworkMeleeManager CreateManager(bool isServer, bool isClient)
        {
            GameObject managerObject = Track(new GameObject("Melee Manager Test"));
            NetworkMeleeManager manager = EditModeLifecycle.AddComponent<NetworkMeleeManager>(managerObject);
            manager.Initialize(isServer, isClient);
            return manager;
        }

        private NetworkMeleeController CreateController(string name)
        {
            GameObject controllerObject = Track(new GameObject(name));
            EditModeLifecycle.AddComponent<Character>(controllerObject);
            return EditModeLifecycle.AddComponent<NetworkMeleeController>(controllerObject);
        }

        private MeleeWeapon CreateComboWeapon(out ComboTree comboTree, out Skill previousSkill)
        {
            MeleeWeapon weapon = Track(ScriptableObject.CreateInstance<MeleeWeapon>());
            weapon.name = "Melee Combo Lease Weapon";

            object selector = GetPrivateField<object>(weapon, "m_Combos");
            FieldInfo sourceField = selector.GetType().GetField(
                "m_CombosFrom",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(sourceField, Is.Not.Null, "Missing ComboSelector source field");
            sourceField.SetValue(selector, System.Enum.ToObject(sourceField.FieldType, 1));
            comboTree = GetPrivateField<ComboTree>(selector, "m_CombosEmbed");

            previousSkill = Track(ScriptableObject.CreateInstance<Skill>());
            previousSkill.name = "Previous Air Combo Skill";
            return weapon;
        }

        private static ComboItem CreateComboItem(Skill skill, MeleeExecute execute)
        {
            var item = new ComboItem();
            SetPrivateField(item, "m_Skill", skill);
            SetPrivateField(item, "m_When", execute);
            return item;
        }

        private static void SetForcedDiagnostics(bool enabled)
        {
            NetworkMeleeDebug.ForceSkillDiagnostics = enabled;
            NetworkMeleeDebug.ForcePacketDiagnostics = enabled;
            NetworkMeleeDebug.ForceInputLockDiagnostics = enabled;
            NetworkMeleeDebug.ForceReactionDiagnostics = enabled;
        }

        private static void SetAttackLeaseWindows(
            NetworkMeleeController controller,
            uint correlationId,
            float comboActiveUntil,
            float hitValidUntil)
        {
            IDictionary leases = GetPrivateField<IDictionary>(controller, "m_ServerAttackLeases");
            object lease = leases[correlationId];
            Assert.That(lease, Is.Not.Null, $"Missing attack lease {correlationId}");
            SetPrivateField(lease, "ComboActiveUntil", comboActiveUntil);
            SetPrivateField(lease, "ExpiresAt", hitValidUntil);
        }

        private static bool IsComboContinuationAllowed(
            NetworkMeleeController controller,
            MeleeWeapon weapon,
            Skill skill,
            uint actorNetworkId,
            int weaponHash,
            int comboNodeId,
            int previousComboNodeId,
            float now)
        {
            return InvokePrivateResult<bool>(
                controller,
                "IsAuthorizedServerComboContinuation",
                new NetworkSkillRequest
                {
                    ActorNetworkId = actorNetworkId,
                    CorrelationId = NetworkCorrelation.Compose(actorNetworkId, unchecked((uint)comboNodeId)),
                    SkillHash = StableHashUtility.GetStableHash(skill.name),
                    WeaponHash = weaponHash,
                    ComboNodeId = comboNodeId,
                    PreviousComboNodeId = previousComboNodeId,
                    ClientTimestamp = now,
                    InputKey = (byte)MeleeKey.A
                },
                weapon,
                skill,
                now);
        }

        private static NetworkMeleeCharacterSnapshot RoundTrip(NetworkMeleeCharacterSnapshot value)
        {
            using BitPacker packer = BitPackerPool.Get();
            PurrNetMeleeValuePackers.Write(packer, value);
            packer.ResetPositionAndMode(true);

            NetworkMeleeCharacterSnapshot result = default;
            PurrNetMeleeValuePackers.Read(packer, ref result);
            return result;
        }

        private static NetworkFreeFlowCombatState RoundTrip(NetworkFreeFlowCombatState value)
        {
            using BitPacker packer = BitPackerPool.Get();
            PurrNetMeleeValuePackers.Write(packer, value);
            packer.ResetPositionAndMode(true);

            NetworkFreeFlowCombatState result = default;
            PurrNetMeleeValuePackers.Read(packer, ref result);
            return result;
        }

        private static NetworkReactionBroadcast RoundTrip(NetworkReactionBroadcast value)
        {
            using BitPacker packer = BitPackerPool.Get();
            PurrNetMeleeValuePackers.Write(packer, value);
            packer.ResetPositionAndMode(true);

            NetworkReactionBroadcast result = default;
            PurrNetMeleeValuePackers.Read(packer, ref result);
            return result;
        }

        private static NetworkMeleeHitRequest RoundTrip(NetworkMeleeHitRequest value)
        {
            using BitPacker packer = BitPackerPool.Get();
            PurrNetMeleeValuePackers.Write(packer, value);
            packer.ResetPositionAndMode(true);

            NetworkMeleeHitRequest result = default;
            PurrNetMeleeValuePackers.Read(packer, ref result);
            return result;
        }

        private static NetworkSkillRequest RoundTrip(NetworkSkillRequest value)
        {
            using BitPacker packer = BitPackerPool.Get();
            PurrNetMeleeValuePackers.Write(packer, value);
            packer.ResetPositionAndMode(true);

            NetworkSkillRequest result = default;
            PurrNetMeleeValuePackers.Read(packer, ref result);
            return result;
        }

        private static NetworkSkillResponse RoundTrip(NetworkSkillResponse value)
        {
            using BitPacker packer = BitPackerPool.Get();
            PurrNetMeleeValuePackers.Write(packer, value);
            packer.ResetPositionAndMode(true);

            NetworkSkillResponse result = default;
            PurrNetMeleeValuePackers.Read(packer, ref result);
            return result;
        }

        private static NetworkSkillBroadcast RoundTrip(NetworkSkillBroadcast value)
        {
            using BitPacker packer = BitPackerPool.Get();
            PurrNetMeleeValuePackers.Write(packer, value);
            packer.ResetPositionAndMode(true);

            NetworkSkillBroadcast result = default;
            PurrNetMeleeValuePackers.Read(packer, ref result);
            return result;
        }

        private T Track<T>(T value) where T : UnityEngine.Object
        {
            m_Cleanup.Add(value);
            return value;
        }

        private static T GetPrivateField<T>(object target, string name)
        {
            FieldInfo field = target.GetType().GetField(
                name,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.That(field, Is.Not.Null, $"Missing field {name}");
            return (T)field.GetValue(target);
        }

        private static void SetPrivateField<T>(object target, string name, T value)
        {
            FieldInfo field = target.GetType().GetField(
                name,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.That(field, Is.Not.Null, $"Missing field {name}");
            field.SetValue(target, value);
        }

        private static void InvokePrivate(object target, string name, params object[] arguments)
        {
            MethodInfo method = target.GetType().GetMethod(
                name,
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(method, Is.Not.Null, $"Missing method {name}");
            method.Invoke(target, arguments);
        }

        private static T InvokePrivateResult<T>(object target, string name, params object[] arguments)
        {
            MethodInfo method = target.GetType().GetMethod(
                name,
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(method, Is.Not.Null, $"Missing method {name}");
            return (T)method.Invoke(target, arguments);
        }

        private static (string status, MeleeHitRejectionReason reason) EvaluateAttackAuthorization(
            NetworkMeleeController controller,
            NetworkMeleeHitRequest request,
            float now,
            bool consume)
        {
            MethodInfo method = controller.GetType().GetMethod(
                "EvaluateAuthoritativeAttackAuthorization",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(method, Is.Not.Null);

            object[] arguments =
            {
                request,
                now,
                consume,
                MeleeHitRejectionReason.None
            };
            object result = method.Invoke(controller, arguments);
            return (result.ToString(), (MeleeHitRejectionReason)arguments[3]);
        }
    }
}
#endif
