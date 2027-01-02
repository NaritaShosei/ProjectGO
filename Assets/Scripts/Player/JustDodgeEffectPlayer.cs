using Cysharp.Threading.Tasks;
using System;
using System.Threading;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// ジャスト回避成功時のヒットストップと画面 Vignette 演出を再生する。
/// 専用 Volume の weight を操作する。色と強さは Profile で設定する。
/// </summary>
public class JustDodgeEffectPlayer : MonoBehaviour
{
    public event Action OnEffectPlaying;

    public void Play(JustDodgeContext context)
    {
        if (ServiceLocator.TryGet(out HitStopManager hitStopManager))
        {
            hitStopManager.Trigger(_hitStopData);
        }

        Stop();
        OnEffectPlaying?.Invoke();

        _vignetteCts = CancellationTokenSource.CreateLinkedTokenSource(destroyCancellationToken);

        PlayVignette(_vignetteCts.Token).Forget();
    }

    public void Stop()
    {
        StopVignette();
    }

    [Header("ヒットストップ設定")]
    [SerializeField] private HitStopData _hitStopData;

    [Header("ポストプロセス設定")]
    [Tooltip("ジャスト回避専用の Volume (Priority 2)")]
    [SerializeField] private Volume _justDodgeVolume;
    [Tooltip("Vignette を最大値で維持する時間")]
    [SerializeField] private float _vignetteDuration = 1f;
    [Tooltip("Vignette を演出前の値へ戻す時間")]
    [SerializeField] private float _vignetteCloseDuration = 0.3f;
    [Tooltip("Vignette を戻す時の補間カーブ")]
    [SerializeField] private AnimationCurve _vignetteCurve = AnimationCurve.Linear(0f, 0f, 1f, 1f);

    private CancellationTokenSource _vignetteCts;

    private void Awake()
    {
        if (_justDodgeVolume == null)
            Debug.LogWarning("[JustDodgeEffectPlayer] ジャスト回避用の Volume が未設定です。", this);
        else
            _justDodgeVolume.weight = 0f;
    }

    private async UniTask PlayVignette(CancellationToken token)
    {
        if (_justDodgeVolume == null) return;

        _justDodgeVolume.weight = 1f;

        try
        {
            if (_vignetteDuration > 0f)
            {
                await UniTask.Delay(
                    TimeSpan.FromSeconds(_vignetteDuration),
                    DelayType.UnscaledDeltaTime,
                    PlayerLoopTiming.Update,
                    token
                );
            }

            float elapsed = 0f;

            while (elapsed < _vignetteCloseDuration)
            {
                elapsed += Time.unscaledDeltaTime;

                float t = Mathf.Clamp01(elapsed / _vignetteCloseDuration);
                float curveValue = _vignetteCurve.Evaluate(t);

                _justDodgeVolume.weight = Mathf.Clamp01(1f - curveValue);

                await UniTask.Yield(token);
            }
        }
        catch (OperationCanceledException)
        {
            return; // 中断時の後始末は StopVignette が行う
        }

        _justDodgeVolume.weight = 0f;
    }

    private void OnDisable()
    {
        Stop();
    }

    private void OnDestroy()
    {
        Stop();
    }

    private void StopVignette()
    {
        _vignetteCts?.Cancel();
        _vignetteCts?.Dispose();
        _vignetteCts = null;

        if (_justDodgeVolume != null)
            _justDodgeVolume.weight = 0f;
    }
}

public struct JustDodgeContext
{
    // KISSの原則には反しているが許して
    // 今後必要になるかもしれないので作った。
    // 不必要なら削除する
}
