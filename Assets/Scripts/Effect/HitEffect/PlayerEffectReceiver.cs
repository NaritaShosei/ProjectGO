using Cysharp.Threading.Tasks;
using System;
using System.Threading;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

//カメラのPostProcessingをONにしないとVolumeエフェクトが動作しないです。

/// <summary>
/// プレイヤーの被ダメージエフェクトを受け取るクラス
/// </summary>
public class PlayerEffectReceiver : MonoBehaviour
{
    public void Init(Player player, EffectManager effectManager)
    {
        StopLowHealthFlash();

        if (_player != null)
        {
            _player.OnDamagedEffect -= HandleDamaged;
            _player.OnHealthChanged -= HandleHealthChanged;
            _player.OnDead -= HandleStopFlash;
        }

        _player = player;
        _effectManager = effectManager;


        if (_player == null)
        {
            Debug.LogError("Player が見つかりません", this);
            enabled = false;
            return;
        }

        if (_effectManager == null)
        {
            Debug.LogError("EffectManager が見つかりません", this);
            enabled = false;
            return;
        }

        // 被弾リアクションの初期化
        DamageReactionInit();
        // 被弾イベントを購読
        _player.OnDamagedEffect += HandleDamaged;
        _vignette = null;

        if (_volume == null || _volume.profile == null)
        {
            Debug.LogWarning("Volume または Profile が設定されていません", this);
            return;
        }

        if (!_volume.profile.TryGet(out _vignette))
        {
            Debug.LogWarning("Vignette が Profile に設定されていません", this);
            return;
        }

        // VignetteのIntensityを有効化
        _vignette.intensity.overrideState = true;
        _vignette.intensity.value = 0f;

        // 低HP専用Volumeを初期状態では無効化
        _volume.weight = 0f;

        if (string.IsNullOrEmpty(_damageEffectKey))
        {
            Debug.LogWarning("_damageEffectKeyが設定されていません", this);
            //エフェクトキーは必要に応じて入れるものなので、nullでもreturnしない    
        }
        
        //低HPイベントを購読
        _player.OnHealthChanged += HandleHealthChanged;
        _player.OnDead += HandleStopFlash;

        // 初期状態ですでにHPが低い場合にも対応
        HandleHealthChanged(
            _player.CurrentHealth,
            _player.MaxHealth,
            0f);
    }

    private Player _player;
    private EffectManager _effectManager;
    private Vignette _vignette;

    /// <summary>
    /// 低HPフラッシュのキャンセルトークン
    /// </summary>
    private CancellationTokenSource _lowHealthCts;

    [SerializeField] private PlayerDamageReaction _damageReaction;

    [Header("Damage Effects"), Tooltip("ダメージ時のエフェクトID")]
    [SerializeField] private string _damageEffectKey;

    [Header("Screen Effects"), Tooltip("画面エフェクト(低HP専用のVolumeを使用して下さい)")]
    [SerializeField] private Volume _volume;
    [SerializeField, Tooltip("消えるまでの時間"), Min(0.01f)] private float _flashDuration = 2.5f;
    [SerializeField, Tooltip("フラッシュの長さ"), Range(0f, 1f)] private float _flashAlpha = 0.5f;

    [Header("Low Health Flash")]
    [SerializeField, Range(0f, 1f)]
    private float _lowHealthThreshold = 0.3f;

    [SerializeField, Tooltip("低HP時のフラッシュ間隔"), Min(0.01f)]
    private float _lowHealthInterval = 1f;

    private void OnDestroy()
    {
        if (_player != null)
        {
            _player.OnDamagedEffect -= HandleDamaged;
            _player.OnHealthChanged -= HandleHealthChanged;
            _player.OnDead -= HandleStopFlash;
        }

        StopLowHealthFlash();
    }

    private void DamageReactionInit()
    {
        if (_damageReaction == null)
        {
            Debug.LogWarning("PlayerDamageReactionが設定されていません");
            return;
        }

        _damageReaction.Init();
    }

    /// <summary>
    /// プレイヤーの被ダメージエフェクトを処理するメソッド
    /// </summary>
    /// <param name="context"></param>
    private void HandleDamaged(PlayerDamageEffectContext context)
    {
        if (_effectManager == null) return;

        if (!string.IsNullOrEmpty(_damageEffectKey))
        {
            _effectManager.PlayEffect(
                _damageEffectKey,
                context.HitPosition);
        }

        if (_damageReaction != null)
        {
            _damageReaction.Play(context.ReactionType);
        }
    }

    /// <summary>
    /// ダメージのフラッシュ画面エフェクトを処理するメソッド
    /// </summary>
    /// <returns></returns>
    private async UniTask PlayFlash(CancellationToken token)
    {
        if (_vignette == null || _flashDuration <= 0f) return;

        // フラッシュ開始
        _volume.weight = 1f;
        _vignette.intensity.value = _flashAlpha;

        //フラッシュエフェクトの更新
        while (_vignette.intensity.value > 0f)
        {
            token.ThrowIfCancellationRequested();

            //フラッシュが０を下回らないように補正
            _vignette.intensity.value = Mathf.MoveTowards(
                   _vignette.intensity.value,
                   0f,
                   Time.unscaledDeltaTime / _flashDuration * _flashAlpha
               );

            await UniTask.Yield(PlayerLoopTiming.Update, token);
        }
        // フラッシュ終了
        _volume.weight = 0f;
    }

    /// <summary>
    /// HPが変化したら呼ばれる
    /// </summary>
    /// <param name="current"></param>
    /// <param name="max"></param>
    /// <param name="change"></param>
    private void HandleHealthChanged(float current, float max, float change)
    {
        // 最大HPが0以下の場合は処理しない
        if (max <= 0f || current <= 0f)
        {
            StopLowHealthFlash();
            return;
        }

        float hpRate = current / max;

        if (hpRate <= _lowHealthThreshold)
        {
            // 既に再生中なら二重起動しない
            if (_lowHealthCts != null) return;

            _lowHealthCts = new CancellationTokenSource();
            LowHealthFlash(_lowHealthCts).Forget();
        }
        else
        {
            StopLowHealthFlash();
        }
    }

    /// <summary>
    /// 低HP時に一定間隔でフラッシュを繰り返す
    /// </summary>
    private async UniTaskVoid LowHealthFlash(CancellationTokenSource cts)
    {
        CancellationToken token = cts.Token;

        try
        {
            while (true)
            {
                // フラッシュを再生
                await PlayFlash(token);

                // 次のフラッシュまで待機
                await UniTask.Delay(
                    TimeSpan.FromSeconds(_lowHealthInterval),
                     ignoreTimeScale: true,
                    cancellationToken: token);
            }
        }
        catch (OperationCanceledException)
        {
            // HPが回復した場合など
        }
        finally
        {
            if (_lowHealthCts == cts)
            {
                _lowHealthCts = null;
            }
            cts.Dispose();
        }
    }

    /// <summary>
    /// 低HPフラッシュを停止する
    /// </summary>
    private void StopLowHealthFlash()
    {
        if (_lowHealthCts != null)
        {
            // フィールドから切り離してキャンセル
            CancellationTokenSource cts = _lowHealthCts;
            _lowHealthCts = null;

            cts.Cancel();
        }

        //フラッシュを強制終了
        if (_volume != null)
        {

           _volume.weight = 0f;
        }
    }

    private void HandleStopFlash()
    {
        StopLowHealthFlash();
    }
}
