using Cysharp.Threading.Tasks;
using System;
using System.Threading;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

/// <summary>
/// 画面全体のモード切替ポストプロセス演出を再生するView。
/// 再生条件とモード変更イベントの購読は ModeChangePostProcessEffectPresenter が担当する。
/// </summary>
public class ModeChangePostProcessEffectPlayer : MonoBehaviour
{
    /// <summary>
    /// コンポーネントが有効になったときに通知する。
    /// Presenter はこれを受けて、現在のモードに見た目を同期する。
    /// </summary>
    public event Action OnEffectEnabled;

    /// <summary>
    /// モード切替の画面演出を最初から再生し、少し遅れて雷エフェクトを生成する。
    /// 再生中に呼んだ場合は、前回の演出を停止してからやり直す。
    /// </summary>
    public async UniTaskVoid Play()
    {
        //前回の演出を停止してから、次の演出を始める。
        StopPostProcess();

        _effectCts = CancellationTokenSource.CreateLinkedTokenSource(destroyCancellationToken);

        PlayEffect(_effectCts.Token).Forget();

        // モーションに合わせてプレイヤー位置へモード変更エフェクトを生成するため遅延を行う。
        if (ServiceLocator.TryGet(out EffectManager effectManager))
        {
            try
            {
                await UniTask.Delay(TimeSpan.FromSeconds(_spawnDelay), cancellationToken: _effectCts.Token);
                var playerTransform = transform;
                var effectPosition = playerTransform.position + _effectOffset;
                effectManager.PlayEffect(_effectName, effectPosition);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[ModeChangePostProcessEffectPlayer] エフェクト再生の遅延中に例外が発生しました: {ex}", this);
                return;
            }
        }
    }

    /// <summary>
    /// 画面演出、ハンマー発光の遷移、色味の遷移をすべて停止する。
    /// 画面演出と色味は通常の状態に戻し、発光はその時点の色のままになる。
    /// </summary>
    public void Stop()
    {
        StopPostProcess();
        StopEmissionChange();
        CancelColorTint(restoreImmediate: true);
    }

    /// <summary>
    /// モード切替の画面演出を停止する。生成待ちの雷エフェクトもキャンセルする。
    /// 雷神モードの色味とハンマー発光には影響しない。
    /// </summary>
    public void StopPostProcess()
    {
        StopEffect();
    }

    /// <summary>
    /// 通常色 → 演出ピーク色 → 常時色、の順に画面の色味を遷移させ、常時色でホールドする。
    /// 雷神モードへ切り替わった瞬間に呼ばれる想定。
    /// </summary>
    public async UniTaskVoid PlayColorTint()
    {
        if (_colorAdjustments == null) return;

        CancellationToken token = RenewTintCts();
        _colorAdjustments.colorFilter.overrideState = true;
        Color start = _colorAdjustments.colorFilter.value;

        try
        {
            await LerpColorFilter(start, _colorFilterTransitionTint, _colorFilterTransitionDuration, token);
            await LerpColorFilter(_colorFilterTransitionTint, _colorFilterSustainTint, _colorFilterSettleDuration, token);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// 現在の色味から通常色へ戻す。雷神モードが終了した瞬間に呼ばれる想定。
    /// </summary>
    public async UniTaskVoid StopColorTint()
    {
        if (_colorAdjustments == null) return;

        CancellationToken token = RenewTintCts();
        Color start = _colorAdjustments.colorFilter.value;

        try
        {
            await LerpColorFilter(start, _originalColorFilter, _colorFilterRevertDuration, token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        _colorAdjustments.colorFilter.overrideState = _originalColorFilterOverride;
    }

    /// <summary>
    /// ハンマーの Emission Map Intensity を対象モードの設定値へ遷移させる。
    /// </summary>
    /// <param name="mode">切り替え先のモード</param>
    /// <param name="immediate">true の場合は遷移せず即座に反映する</param>
    public void ChangeHammerEmission(PlayerMode mode, bool immediate = false)
    {
        if (!InitializeHammerEmission()) return;

        StopEmissionChange();

        float targetIntensity = mode == PlayerMode.Thunder
            ? _thunderEmissionIntensity
            : _warriorEmissionIntensity;
        Color targetColor = _hammerEmissionBaseColor * Mathf.Pow(2f, targetIntensity);

        if (immediate || _changeDuration <= 0f)
        {
            ApplyHammerEmissionColor(targetColor);
            return;
        }

        _emissionCts = CancellationTokenSource.CreateLinkedTokenSource(destroyCancellationToken);
        ChangeHammerEmissionAsync(targetColor, _emissionCts.Token).Forget();
    }

    [Header("Volume")]
    [Tooltip("雷神モードの色味を操作する Global Volume")]
    [SerializeField] private Volume _volume;
    [Tooltip("モードチェンジ演出専用の Volume (Priority 1)")]
    [SerializeField] private Volume _modeChangeVolume;

    [Header("時間設定")]
    [Tooltip("演出全体の再生時間")]
    [SerializeField, Min(0.01f)] private float _duration = 1.1f;
    [Tooltip("演出の強さの時間変化")]
    [SerializeField]
    private AnimationCurve _impactCurve = new AnimationCurve(
        new Keyframe(0f, 0f),
        new Keyframe(0.18f, 1f),
        new Keyframe(0.42f, 0.55f),
        new Keyframe(1f, 0f));

    [Header("エフェクト設定")]
    [SerializeField] private string _effectName = "ModeChangeLightning";
    [SerializeField] private Vector3 _effectOffset = new Vector3(0f, 2f, 0f);
    [Tooltip("エフェクト再生までの遅延時間(秒)。演出のピークに合わせる")]
    [SerializeField] private float _spawnDelay = 0.4f;

    [Header("色味 (雷神モード)")]
    [Tooltip("モード切替演出中に一瞬強くかける色")]
    [SerializeField] private Color _colorFilterTransitionTint = new Color(0.6f, 0.85f, 1f);
    [Tooltip("演出後、雷神モード中に常時うっすらかけ続ける色")]
    [SerializeField] private Color _colorFilterSustainTint = new Color(0.9f, 0.97f, 1f);
    [Tooltip("通常色から演出ピーク色へ到達するまでの時間（秒）")]
    [SerializeField, Min(0.01f)] private float _colorFilterTransitionDuration = 0.3f;
    [Tooltip("演出ピーク色から常時色へ落ち着くまでの時間（秒）")]
    [SerializeField, Min(0.01f)] private float _colorFilterSettleDuration = 0.5f;
    [Tooltip("雷神モード終了時、通常色へ戻るまでの時間（秒）")]
    [SerializeField, Min(0.01f)] private float _colorFilterRevertDuration = 0.4f;

    [Header("マテリアル設定")]
    /// <summary>発光を変化させるハンマーの Renderer</summary>
    [SerializeField] private Renderer _hammerRenderer;
    /// <summary>発光の遷移にかける時間（秒）。0 の場合は即座に切り替える</summary>
    [SerializeField, Min(0f)] private float _changeDuration = 0.5f;
    [Tooltip("闘神モード時の Emission Map Intensity")]
    [SerializeField] private float _warriorEmissionIntensity = 1f;
    [Tooltip("雷神モード時の Emission Map Intensity")]
    [SerializeField] private float _thunderEmissionIntensity = 4f;

    /// <summary>Global Volume の色味設定</summary>
    private ColorAdjustments _colorAdjustments;
    /// <summary>画面演出と雷エフェクト生成のキャンセル用</summary>
    private CancellationTokenSource _effectCts;
    /// <summary>ハンマー発光の遷移のキャンセル用</summary>
    private CancellationTokenSource _emissionCts;
    /// <summary>色味の遷移のキャンセル用</summary>
    private CancellationTokenSource _tintCts;
    /// <summary>変更前の colorFilter の値</summary>
    private Color _originalColorFilter = Color.white;
    /// <summary>変更前の colorFilter の Override 状態</summary>
    private bool _originalColorFilterOverride;
    /// <summary>ハンマーに発光色を反映するためのプロパティブロック</summary>
    private MaterialPropertyBlock _hammerPropertyBlock;
    /// <summary>強度を掛ける前の発光の基本色</summary>
    private Color _hammerEmissionBaseColor = Color.white;
    /// <summary>現在適用している発光色</summary>
    private Color _currentHammerEmissionColor;
    /// <summary>発光の初期化が完了したかどうか</summary>
    private bool _isHammerEmissionInitialized;
    /// <summary>シェーダープロパティ _EmissionColor の ID</summary>
    private static readonly int _emissionColorId = Shader.PropertyToID("_EmissionColor");

    /// <summary>演出用 Volume の weight を 0 にし、色味と発光の初期値を取得する。</summary>
    private void Awake()
    {
        if (_modeChangeVolume == null)
            Debug.LogWarning("[ModeChangePostProcessEffectPlayer] モードチェンジ用の Volume が未設定です。", this);
        else
            _modeChangeVolume.weight = 0f;

        CacheVolumeComponents();
        InitializeHammerEmission();
    }

    /// <summary>有効化を通知する。</summary>
    private void OnEnable()
    {
        // Presenter側で、無効中に変更された現在モードへ見た目を同期する。
        OnEffectEnabled?.Invoke();
    }

    /// <summary>無効化されるときに、すべての演出を停止する。</summary>
    private void OnDisable()
    {
        Stop();
    }

    /// <summary>Global Volume から ColorAdjustments を取得し、元の色味を保存する。</summary>
    private void CacheVolumeComponents()
    {
        if (_volume == null)
        {
            Debug.LogWarning("[ModeChangePostProcessEffectPlayer] Volume が存在しません。", this);
            return;
        }

        if (_volume.profile == null)
        {
            Debug.LogWarning("[ModeChangePostProcessEffectPlayer] Volume Profile が存在しません。", this);
            return;
        }

        _volume.profile.TryGet(out _colorAdjustments);

        if (_colorAdjustments != null)
        {
            _originalColorFilter = _colorAdjustments.colorFilter.value;
            _originalColorFilterOverride = _colorAdjustments.colorFilter.overrideState;
        }
    }

    /// <summary>
    /// _impactCurve に沿って、演出用 Volume の weight を _duration 秒かけて変化させる。
    /// タイムスケールの影響を受けない。
    /// </summary>
    /// <param name="token">演出を中断するためのトークン</param>
    private async UniTask PlayEffect(CancellationToken token)
    {
        if (_modeChangeVolume == null) return;

        float elapsed = 0f;

        try
        {
            while (elapsed < _duration)
            {
                elapsed += Time.unscaledDeltaTime;
                float normalizedTime = Mathf.Clamp01(elapsed / _duration);
                _modeChangeVolume.weight = Mathf.Clamp01(_impactCurve.Evaluate(normalizedTime));

                await UniTask.Yield(PlayerLoopTiming.Update, token);
            }
        }
        catch (OperationCanceledException)
        {
            return; // 中断時の後始末は StopEffect が行う
        }

        _modeChangeVolume.weight = 0f;
    }


    /// <summary>実行中の画面演出をキャンセルし、演出用 Volume の weight を 0 に戻す。</summary>
    private void StopEffect()
    {
        _effectCts?.Cancel();
        _effectCts?.Dispose();
        _effectCts = null;

        if (_modeChangeVolume != null)
            _modeChangeVolume.weight = 0f;
    }

    /// <summary>
    /// ハンマーのマテリアルから、発光の基本色と現在の色を取得する。
    /// 取得に成功した後は、再取得しない。
    /// </summary>
    /// <returns>発光を操作できる場合は true</returns>
    private bool InitializeHammerEmission()
    {
        if (_isHammerEmissionInitialized) return true;
        if (_hammerRenderer == null) return false;

        Material material = _hammerRenderer.sharedMaterial;
        if (material == null || !material.HasProperty(_emissionColorId))
        {
            Debug.LogWarning(
                "[ModeChangePostProcessEffectPlayer] ハンマーのマテリアルに _EmissionColor がありません。",
                this);
            return false;
        }

        _hammerPropertyBlock = new MaterialPropertyBlock();
        Color emissionColor = material.GetColor(_emissionColorId);
        float maxComponent = Mathf.Max(emissionColor.r, emissionColor.g, emissionColor.b);
        float currentIntensity = maxComponent > 1f ? Mathf.Log(maxComponent, 2f) : 0f;

        _hammerEmissionBaseColor = emissionColor / Mathf.Pow(2f, currentIntensity);
        if (_hammerEmissionBaseColor.maxColorComponent <= 0f)
            _hammerEmissionBaseColor = Color.white;

        _currentHammerEmissionColor = emissionColor;
        _isHammerEmissionInitialized = true;
        return true;
    }

    /// <summary>現在の発光色から目標色まで、_changeDuration 秒かけて補間する。</summary>
    /// <param name="targetColor">遷移先の HDR 発光色</param>
    /// <param name="token">遷移を中断するためのトークン</param>
    private async UniTaskVoid ChangeHammerEmissionAsync(Color targetColor, CancellationToken token)
    {
        Color startColor = _currentHammerEmissionColor;
        float elapsed = 0f;

        try
        {
            while (elapsed < _changeDuration)
            {
                elapsed += Time.deltaTime;
                ApplyHammerEmissionColor(Color.Lerp(startColor, targetColor,
                    Mathf.Clamp01(elapsed / _changeDuration)));
                await UniTask.Yield(PlayerLoopTiming.Update, token);
            }

            ApplyHammerEmissionColor(targetColor);
        }
        catch (OperationCanceledException)
        {
            // 次のモード変更時は、その時点の色から新しい遷移を開始する。
        }
    }

    /// <summary>MaterialPropertyBlock で発光色を反映する。マテリアル自体は変更しない。</summary>
    /// <param name="color">適用する HDR 発光色</param>
    private void ApplyHammerEmissionColor(Color color)
    {
        _hammerRenderer.GetPropertyBlock(_hammerPropertyBlock);
        _hammerPropertyBlock.SetColor(_emissionColorId, color);
        _hammerRenderer.SetPropertyBlock(_hammerPropertyBlock);
        _currentHammerEmissionColor = color;
    }

    /// <summary>実行中の発光遷移をキャンセルする。</summary>
    private void StopEmissionChange()
    {
        _emissionCts?.Cancel();
        _emissionCts?.Dispose();
        _emissionCts = null;
    }

    /// <summary>実行中の色味遷移を打ち切り、新しい遷移用のトークンを発行する。</summary>
    /// <returns>新しい遷移に使うトークン</returns>
    private CancellationToken RenewTintCts()
    {
        _tintCts?.Cancel();
        _tintCts?.Dispose();
        _tintCts = CancellationTokenSource.CreateLinkedTokenSource(destroyCancellationToken);
        return _tintCts.Token;
    }

    /// <summary>実行中の色味遷移を打ち切る。restoreImmediateがtrueなら通常色へ即座に戻す。</summary>
    /// <param name="restoreImmediate">true の場合は通常色へ即座に戻す</param>
    private void CancelColorTint(bool restoreImmediate)
    {
        _tintCts?.Cancel();
        _tintCts?.Dispose();
        _tintCts = null;

        if (restoreImmediate && _colorAdjustments != null)
        {
            _colorAdjustments.colorFilter.value = _originalColorFilter;
            _colorAdjustments.colorFilter.overrideState = _originalColorFilterOverride;
        }
    }

    /// <summary>colorFilterをfromからtoへduration秒かけて補間する。</summary>
    /// <param name="from">開始色</param>
    /// <param name="to">終了色</param>
    /// <param name="duration">遷移時間（秒）</param>
    /// <param name="token">遷移を中断するためのトークン</param>
    private async UniTask LerpColorFilter(Color from, Color to, float duration, CancellationToken token)
    {
        duration = Mathf.Max(0.0001f, duration);
        float elapsed = 0f;

        while (elapsed < duration)
        {
            elapsed += Time.unscaledDeltaTime;
            _colorAdjustments.colorFilter.value = Color.Lerp(from, to, Mathf.Clamp01(elapsed / duration));
            await UniTask.Yield(PlayerLoopTiming.Update, token);
        }

        _colorAdjustments.colorFilter.value = to;
    }
}
