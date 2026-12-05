#if GC2_MELEE
using System;
using System.Collections.Generic;
using GameCreator.Runtime.Melee;
using UnityEngine;

namespace Arawn.GameCreator2.Networking.Melee
{
    [Serializable]
    public sealed class NetworkMeleeParryCounterSet
    {
        public MeleeWeapon Weapon;
        [Tooltip("Direct counter Skills for this weapon. Use distinct Skill asset names across the project.")]
        public Skill[] Skills = Array.Empty<Skill>();
    }

    public partial class NetworkMeleeManager
    {
        [Header("Automatic Parry Counters")]
        [Tooltip("Optional. Assign the same weapon and counter Skills on every peer, including a dedicated server. Used by Play Network Parry Counter.")]
        [SerializeField] private NetworkMeleeParryCounterSet[] m_ParryCounters = Array.Empty<NetworkMeleeParryCounterSet>();

        // Keep this catalog local to the active manager: unloading a scene must not leave its
        // off-combo Skills in the ordinary, process-wide direct-play registry.
        private readonly Dictionary<int, Skill> m_ParrySkillsByHash = new();
        private readonly Dictionary<MeleeWeapon, List<Skill>> m_ParrySkillsByWeapon = new();

        private void RebuildParryCounterCatalog()
        {
            m_ParrySkillsByHash.Clear();
            m_ParrySkillsByWeapon.Clear();
            if (m_ParryCounters == null) return;
            foreach (NetworkMeleeParryCounterSet set in m_ParryCounters)
            {
                if (set?.Weapon == null || set.Skills == null) continue;
                foreach (Skill skill in set.Skills)
                {
                    if (skill == null) continue;
                    int hash = StableHashUtility.GetStableHash(skill.name);
                    if (hash == 0) continue;
                    if (m_ParrySkillsByHash.TryGetValue(hash, out Skill existing) && existing != skill)
                    {
                        if (existing != null) Debug.LogWarning($"[NetworkMeleeManager] Ambiguous parry counter Skill name/hash: '{skill.name}'. Use unique asset names.", this);
                        m_ParrySkillsByHash[hash] = null;
                        continue;
                    }
                    m_ParrySkillsByHash[hash] = skill;
                    RegisterReaction(skill.SyncReaction);
                    if (!m_ParrySkillsByWeapon.TryGetValue(set.Weapon, out var skills))
                        m_ParrySkillsByWeapon.Add(set.Weapon, skills = new List<Skill>());
                    if (!skills.Contains(skill)) skills.Add(skill);
                }
            }
            foreach (List<Skill> list in m_ParrySkillsByWeapon.Values)
                list.RemoveAll(skill => m_ParrySkillsByHash[StableHashUtility.GetStableHash(skill.name)] != skill);
        }

        internal bool HasParryCounterSkills => m_ParrySkillsByHash.Count != 0;

        internal bool IsParryCounterSkill(int hash) => m_ParrySkillsByHash.ContainsKey(hash);

        internal Skill FindParryCounterSkill(MeleeWeapon weapon, int hash)
        {
            return weapon != null && m_ParrySkillsByHash.TryGetValue(hash, out Skill skill) && skill != null &&
                   (!s_SkillRegistry.TryGetValue(hash, out var ordinary) || ordinary.Skill == skill) &&
                   m_ParrySkillsByWeapon.TryGetValue(weapon, out var skills) && skills.Contains(skill)
                ? skill : null;
        }

        internal Skill PickParryCounterSkill(MeleeWeapon weapon)
        {
            if (weapon == null || !m_ParrySkillsByWeapon.TryGetValue(weapon, out var skills) || skills.Count == 0)
                return null;
            Skill chosen = skills[UnityEngine.Random.Range(0, skills.Count)];
            return chosen != null ? FindParryCounterSkill(weapon, StableHashUtility.GetStableHash(chosen.name)) : null;
        }
    }
}
#endif
