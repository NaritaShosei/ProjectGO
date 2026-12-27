using UnityEngine;

public struct PlayerDamageEffectContext
{
    public Vector3 HitPosition;
    public DamageReactionType ReactionType;
    public bool ReachedZeroHealth;
    public bool SuppressDamageVoice;
}
