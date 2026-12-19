using Cysharp.Threading.Tasks;
using UnityEngine;

/// <summary>
/// プレイヤー被弾時に再生されるリアクション
/// </summary>
public class PlayerDamageReaction : MonoBehaviour
{
    public void Init()
    {
        if (!ServiceLocator.TryGet(out _cameraManager))
        {
            Debug.LogError("カメラが見つかりません");
        }

        if (!ServiceLocator.TryGet(out _hitStopManager))
        {
            Debug.LogError("ヒットストップマネージャーが見つかりません");
        }
    }

    /// <summary>
    /// 被弾の強さに応じて画面シェイクとヒットストップを実行する
    /// </summary>
    /// <param name="damageReactionType"></param>
    public void Play(DamageReactionType damageReactionType)
    {
        ReactionSettings settings = GetSettings(damageReactionType);

        if (settings == null)
        {
            Debug.LogWarning(
                $"{damageReactionType} のリアクション設定がありません",
                this);

            return;
        }

        //カメラシェイク再生
        if (_cameraManager != null)
        {
            _cameraManager.ExecutionCameraShake(settings.ShakeData).Forget();
        }

        //ヒットストップ再生
        if (_hitStopManager != null && settings.HitStopDuration > 0f)
        {
            _hitStopManager.TriggerDirect(settings.HitStopDuration, HitStopTargetGroup.All & ~HitStopTargetGroup.Camera & ~HitStopTargetGroup.Time & ~HitStopTargetGroup.ThunderGauge, settings.TimeScale);
        }
    }

    [System.Serializable]
    private class ReactionSettings
    {
        [Tooltip("画面シェイクの設定")]
        public CameraShakeData ShakeData;

        [Tooltip("ヒットストップの停止時間")]
        public float HitStopDuration;
        [Tooltip("タイムスケール"), Range(0f, 1f)]
        public float TimeScale;
    }

    [Header("Damage Reaction Setting(被弾の強さごとのリアクション設定)")]
    [SerializeField] private ReactionSettings _small;
    [SerializeField] private ReactionSettings _medium;
    [SerializeField] private ReactionSettings _large;
    private CameraManager _cameraManager;
    private HitStopManager _hitStopManager;

    /// <summary>
    /// 被弾の強さに対応した設定を取得する
    /// </summary>
    /// <param name="damageReactionType"></param>
    /// <returns></returns>
    private ReactionSettings GetSettings(DamageReactionType damageReactionType)
    {
        switch (damageReactionType)
        {
            case DamageReactionType.Small:
                return _small;
            case DamageReactionType.Medium:
                return _medium;
            case DamageReactionType.Large:
                return _large;
            default: return null;
        }
    }
}
