using System;
using UnityEngine;
using UnityEngine.SocialPlatforms;

public class PlayerAnimationController : MonoBehaviour, IAnimationController, IModeChangeAnimationController
{
    private const float DownDamageBlendSeconds = 0.25f;
    private const float DownDamageStartTimeoutSeconds = 1f;

    public void Init(PlayerStateManager stateManager, IModeController modeController)
    {
        _stateManager = stateManager;
        _modeController = modeController;

        _stateManager.OnStateChanged += OnStateChanged;
        _modeController.OnModeChanged += OnModeChanged;
    }

    // 遷移元の通知が、新しく開始した攻撃やチャージへ混入するのを防ぐ。
    public int CombatAnimationVersion { get; private set; }

    public event Action OnAttackComplete;
    public event Action OnComboWindowStart;
    public event Action OnComboWindowEnd;
    public event Action OnModeChangeReady;
    public event Action<int, int> OnAttackExecute;
    public event Action OnModeChangeComplete;
    public event Action OnComboTransition;
    public event Action OnDodgeInvincibilityStart;
    public event Action OnDodgeEnd;
    public event Action OnChargeReady;
    public event Action<float> OnDownLoopProgress;
    public event Action OnDownRecoveryStart;
    public event Action OnDownRecoveryEnd;
    public event Action<float> OnDownRecoveryProgress;


    /// <summary>被弾アニメーション終了イベント（PlayerMovementやPlayerが購読）</summary>
    public event Action OnDamagedEnd;

    // ── IAnimationController ──────────────────────────────────
    public void AnimEvent_AttackExecute() => AnimEvent_AttackExecute(0, 1);
    public void AnimEvent_AttackExecute(int hitIndex) => AnimEvent_AttackExecute(hitIndex, hitIndex + 1);
    public void AnimEvent_AttackExecute(int hitIndex, int hitCount) => OnAttackExecute?.Invoke(hitIndex, hitCount);
    public void AnimEvent_AttackComplete() => OnAttackComplete?.Invoke();
    public void AnimEvent_ComboWindowStart() => OnComboWindowStart?.Invoke();
    public void AnimEvent_ComboWindowEnd() => OnComboWindowEnd?.Invoke();
    public void AnimEvent_ModeChangeReady() => OnModeChangeReady?.Invoke();
    public void AnimEvent_ModeChangeComplete()
    {
        if (_stateManager.CurrentState != PlayerState.ModeChanging) return;
        _animator.SetInteger(AnimParams.PlayerMode, (int)_modeController.CurrentMode);
        _animator.ResetTrigger(AnimParams.ModeChange);
        MoveCrossFade();
        OnModeChangeComplete?.Invoke();
    }
    public void AnimEvent_ComboTransition() => OnComboTransition?.Invoke();

    /// <summary>被弾アニメーション終了をSMBから受け取る</summary>
    public void AnimEvent_DamagedEnd() => OnDamagedEnd?.Invoke();

    public void RecoverCompletedDamageReaction()
    {
        // 死亡・ダウンへの移行後に、古い被弾ステートから操作を復帰させない。
        if (_stateManager == null || !_stateManager.IsDamaged()) return;

        _animator.ResetTrigger(AnimParams.Damaged);
        MoveCrossFade();
    }

    public void SetDamageReaction(DamageReactionType reactionType)
    {
        _animator.SetInteger(AnimParams.DamageReaction, (int)reactionType);
    }

    public void PlayDamageBeforeDown(DamageReactionType reactionType)
    {
        int damageState = Animator.StringToHash(reactionType switch
        {
            DamageReactionType.Large => "Base Layer.DamageLarge",
            DamageReactionType.Medium => "Base Layer.DamageMedium",
            _ => "Base Layer.DamageSmall"
        });

        if (!_animator.HasState(AnimParams.BaseLayer, damageState))
            return;

        _damageBeforeDownState = damageState;
        _damageBeforeDownStartFrame = Time.frameCount;
        _damageBeforeDownStarted = false;
        _damageBeforeDownStartDeadline = Time.unscaledTime + DownDamageStartTimeoutSeconds;

        // HP が 0 になった直後のダウントリガーを取り消し、被弾を先に再生する。
        _animator.ResetTrigger(AnimParams.Down);
        _animator.ResetTrigger(AnimParams.Damaged);
        _animator.CrossFadeInFixedTime(
            damageState, DownDamageBlendSeconds, AnimParams.BaseLayer, 0f);
    }

    public void AnimEvent_DodgeInvincibilityStart() => OnDodgeInvincibilityStart?.Invoke();
    public void AnimEvent_DodgeEnd() => OnDodgeEnd?.Invoke();

    public void AnimEvent_ChargeReady() => OnChargeReady?.Invoke();

    // ── 移動アニメーション ───────────────────────────────────

    /// <summary>
    /// 通常移動: Speed パラメータを更新してBlendTreeでアニメーション切り替え。
    /// </summary>
    public void UpdateMoveAnimation(float speed)
    {
        _animator.SetFloat(AnimParams.Speed, speed, 0.1f, Time.deltaTime);
        _animator.SetFloat(AnimParams.MoveX, 0f, 0.1f, Time.deltaTime);
        _animator.SetFloat(AnimParams.MoveY, speed, 0.1f, Time.deltaTime);
    }

    /// <summary>
    /// ロックオン中の8方向移動: MoveX / MoveY を更新。
    /// inputDir はカメラ空間の入力方向、playerForward はプレイヤー正面方向。
    /// </summary>
    public void UpdateLockedMoveAnimation(Vector2 inputDir, Vector3 playerForward, Vector3 cameraRight)
    {
        // ワールド空間の移動方向をプレイヤーローカル空間に変換
        Vector3 worldDir = (cameraRight * inputDir.x + Vector3.ProjectOnPlane(
            Camera.main ? Camera.main.transform.forward : Vector3.forward, Vector3.up).normalized * inputDir.y);
        worldDir.y = 0f;

        float magnitude = worldDir.magnitude;
        float localX = 0f, localY = 0f;

        if (magnitude > 0.01f)
        {
            Vector3 normDir = worldDir.normalized;
            Vector3 fwd = playerForward; fwd.y = 0f; fwd.Normalize();
            Vector3 right = Vector3.Cross(Vector3.up, fwd).normalized;

            localX = Vector3.Dot(normDir, right) * magnitude;
            localY = Vector3.Dot(normDir, fwd) * magnitude;
        }

        _animator.SetFloat(AnimParams.MoveX, localX, 0.1f, Time.deltaTime);
        _animator.SetFloat(AnimParams.MoveY, localY, 0.1f, Time.deltaTime);
        _animator.SetFloat(AnimParams.Speed, magnitude, 0.1f, Time.deltaTime);
    }

    /// <summary>
    /// 現在のモードに応じた移動ステートへクロスフェードする。
    /// </summary>
    public void MoveCrossFade(float transitionDuration = 0.1f)
    {
        string stateName;

        if (_isLockedOn && _modeController.CurrentMode != PlayerMode.Thunder)
        {
            stateName = _modeController.CurrentMode switch
            {
                PlayerMode.Warrior => AnimParams.WarriorLockedMove,
                _ => null
            };
        }
        else
        {
            stateName = _modeController.CurrentMode switch
            {
                PlayerMode.Warrior => AnimParams.WarriorFreeMove,
                PlayerMode.Thunder => AnimParams.ThunderFreeMove,
                _ => null
            };
        }

        if (!string.IsNullOrEmpty(stateName))
        {
            _animator.CrossFadeInFixedTime(stateName, transitionDuration);
        }
    }

    // ── 攻撃アニメーション ───────────────────────────────────

    public void PlayAttack(int attackId)
    {
        CombatAnimationVersion++;
        _animator.SetInteger(AnimParams.AttackId, attackId);
        _animator.SetTrigger(AnimParams.Attack);
    }

    public void PlayAttackBlend(int attackId, string stateName, float transitionDuration = 0.1f)
    {
        CombatAnimationVersion++;
        if (!string.IsNullOrEmpty(stateName))
        {
            int stateHash = Animator.StringToHash(stateName);
            AnimatorStateInfo currentState = _animator.GetCurrentAnimatorStateInfo(0);

            // 同じ攻撃ステートへのCrossFadeは、旧・新ステートのSMBコールバックを
            // 同時に走らせる。攻撃完了後すぐ同じ初段を再生する場合は直接再生し、
            // 前回分のイベントが新しい攻撃へ混入するのを防ぐ。
            if (currentState.shortNameHash == stateHash
                || currentState.fullPathHash == stateHash)
            {
                _animator.Play(stateName, 0, 0f);
                return;
            }

            _animator.CrossFadeInFixedTime(stateName, transitionDuration, 0);
        }
        else
        {
            _animator.SetInteger(AnimParams.AttackId, attackId);
            _animator.SetTrigger(AnimParams.Attack);
        }
    }

    /// <summary>
    /// チャージアニメーションを再生する。
    /// 各チャージ段階のAttackDataが持つChargeAnimationStateNameで直接遷移。
    /// </summary>
    public void PlayChargeAnimation(string stateName, float transitionDuration = 0.1f)
    {
        if (string.IsNullOrEmpty(stateName)) return;
        CombatAnimationVersion++;
        _animator.CrossFadeInFixedTime(stateName, transitionDuration, 0);
    }

    // ── 回避アニメーション ───────────────────────────────────

    /// <summary>
    /// 通常回避（ロックオンなし）: ステート名を直接指定して再生。
    /// </summary>
    public void PlayDodge()
    {
        _animator.SetFloat(AnimParams.DodgeX, 0);
        _animator.SetFloat(AnimParams.DodgeY, 1);
        _animator.SetTrigger(AnimParams.Dodge);
    }

    /// <summary>
    /// ロックオン中の8方向回避: DodgeX / DodgeY をセットしてトリガー発火。
    /// inputDir はカメラ空間の入力方向をプレイヤーローカルに変換した値。
    /// </summary>
    public void PlayLockedDodge(float localX, float localY, float transitionDuration = 0.1f)
    {
        _animator.SetFloat(AnimParams.DodgeX, localX);
        _animator.SetFloat(AnimParams.DodgeY, localY);
        _animator.SetTrigger(AnimParams.Dodge);
    }

    /// <summary>回避終了通知が欠落した場合、古い通知を無効にして移動へ戻す。</summary>
    public void RecoverInterruptedDodge()
    {
        if (_stateManager == null || !_stateManager.IsDodging()) return;
        CombatAnimationVersion++;
        _animator.ResetTrigger(AnimParams.Dodge);
        MoveCrossFade();
    }

    // ── ヒットストップ ───────────────────────────────────────

    public void SetAnimSpeed(float speed)
    {
        if (speed == 1f)
        {
            if (_isSpeedChanging)
            {
                _animator.speed = _beforeAnimSpeed;
                _isSpeedChanging = false;
            }
            return;
        }

        if (!_isSpeedChanging)
        {
            _beforeAnimSpeed = _animator.speed;
            _isSpeedChanging = true;
        }

        _animator.speed = _beforeAnimSpeed * speed;
    }

    // ── ダウン時 ────────────────────────────────────────────
    public void AnimEvent_DownRecoveryStart() => OnDownRecoveryStart?.Invoke();

    /// <summary>
    /// ダウン回復アニメーション終了イベントを発火する。
    /// </summary>
    public void AnimEvent_DownRecoveryEnd()
    {
        OnDownRecoveryEnd?.Invoke();
    }

    /// <summary>
    /// ダウン回復アニメーションの進行状況イベントを発火する。
    /// </summary>
    /// <param name="normalizedTime"></param>
    public void AnimEvent_DownRecoveryProgress(float normalizedTime)
    {
        OnDownRecoveryProgress?.Invoke(
            Mathf.Clamp01(normalizedTime)
        );
    }

    /// ── その他 ─────────────────────────────────────────────
    /// <summary>
    /// ロックオンのON/OFFをアニメーションに伝える。
    /// </summary>
    public void SetLockedOn(bool isLockedOn)
    {
        _isLockedOn = isLockedOn;
        ApplyLockedOnAnimationParameter(_modeController.CurrentMode);
    }

    public void OnDestroy()
    {
        if (_stateManager != null)
            _stateManager.OnStateChanged -= OnStateChanged;
        if (_modeController != null)
            _modeController.OnModeChanged -= OnModeChanged;
    }

    // ── Inspector ───────────────────────────────────────────
    [SerializeField] private Animator _animator;

    // ── Private ─────────────────────────────────────────────
    private PlayerStateManager _stateManager;
    private IModeController _modeController;
    private float _beforeAnimSpeed = 1f;
    private bool _isSpeedChanging = false;
    private bool _isLockedOn = false;
    private bool _modeChangePendingDuringDodge;
    private int _damageBeforeDownState;
    private int _damageBeforeDownStartFrame;
    private bool _damageBeforeDownStarted;
    private float _damageBeforeDownStartDeadline;

    private static class AnimParams
    {
        // Layer
        public const int BaseLayer = 0;

        // State
        public static readonly int KnockDownStart =
            Animator.StringToHash("Base Layer.Knock_Down_Start");
        public static readonly int KnockDownLoop =
            Animator.StringToHash("Base Layer.Knock_Down_Loop");

        public const string WarriorFreeMove =
            "Base Layer.Warrior.Warrior_FreeMove";

        public const string WarriorLockedMove =
            "Base Layer.Warrior.Warrior_LockedMove";

        public const string ThunderFreeMove =
            "Base Layer.Thunder.Thunder_FreeMove";

        public const string ModeChangeToThunder =
            "ModeChangeToThunder";

        // Float
        public static readonly int Speed = Animator.StringToHash("Speed");
        public static readonly int MoveX = Animator.StringToHash("MoveX");
        public static readonly int MoveY = Animator.StringToHash("MoveY");
        public static readonly int DodgeX = Animator.StringToHash("DodgeX");
        public static readonly int DodgeY = Animator.StringToHash("DodgeY");

        // Int
        public static readonly int AttackId = Animator.StringToHash("AttackId");
        public static readonly int PlayerMode = Animator.StringToHash("PlayerMode");
        public static readonly int DamageReaction = Animator.StringToHash("DamageReaction");
        public static readonly int Down = Animator.StringToHash("Down");

        // Bool
        public static readonly int IsCharging = Animator.StringToHash("IsCharging");
        public static readonly int IsLockedOn = Animator.StringToHash("IsLockedOn");

        // Trigger
        public static readonly int Attack = Animator.StringToHash("Attack");
        public static readonly int Dodge = Animator.StringToHash("Dodge");
        public static readonly int Damaged = Animator.StringToHash("Damaged");
        public static readonly int Dead = Animator.StringToHash("Dead");
        public static readonly int ModeChange = Animator.StringToHash("ModeChange");
    }

    private void Awake()
    {
        // BodyUpperレイヤーは不要になったので取得のみ
        // （攻撃のアニメーションレイヤー管理はAttackData側に委ねる）
    }

    private void LateUpdate()
    {
        UpdateDamageBeforeDown();

        if (_stateManager?.IsDown() != true || _damageBeforeDownState != 0)
            return;

        const int layer = AnimParams.BaseLayer;
        AnimatorStateInfo state = _animator.GetCurrentAnimatorStateInfo(layer);
        if (state.fullPathHash != AnimParams.KnockDownLoop && _animator.IsInTransition(layer))
            state = _animator.GetNextAnimatorStateInfo(layer);

        if (state.fullPathHash == AnimParams.KnockDownLoop)
            OnDownLoopProgress?.Invoke(state.normalizedTime);
    }

    private void UpdateDamageBeforeDown()
    {
        if (_damageBeforeDownState == 0)
            return;

        if (!_stateManager.IsDown())
        {
            _damageBeforeDownState = 0;
            return;
        }

        if (Time.frameCount == _damageBeforeDownStartFrame)
            return;

        const int layer = AnimParams.BaseLayer;
        bool isInTransition = _animator.IsInTransition(layer);
        if (isInTransition
            && _animator.GetNextAnimatorStateInfo(layer).fullPathHash == _damageBeforeDownState)
        {
            _damageBeforeDownStarted = true;
            return;
        }

        AnimatorStateInfo current = _animator.GetCurrentAnimatorStateInfo(layer);
        if (current.fullPathHash == _damageBeforeDownState)
        {
            _damageBeforeDownStarted = true;
            if (current.normalizedTime < 1f && !isInTransition)
                return;
        }

        // 別の遷移に上書きされて被弾が始まらない場合も、待機期限でダウンに進む。
        if (!_damageBeforeDownStarted && Time.unscaledTime < _damageBeforeDownStartDeadline)
            return;

        _damageBeforeDownState = 0;
        _animator.CrossFadeInFixedTime(
            AnimParams.KnockDownStart, DownDamageBlendSeconds, layer, 0f);
    }

    private void OnStateChanged(PlayerState oldState, PlayerState newState)
    {
        // ヒットストップ中でも、入力が成立した時点で遷移元の通知を無効にする。
        if (newState is PlayerState.ModeChanging or PlayerState.Dodge
            or PlayerState.Damaged or PlayerState.Down or PlayerState.Dead)
            CombatAnimationVersion++;

        if (oldState == PlayerState.Dodge && _modeChangePendingDuringDodge)
        {
            _modeChangePendingDuringDodge = false;
            ApplyModeChange(_modeController.CurrentMode, true);
        }

        switch (newState)
        {
            case PlayerState.Charging:
                _animator.SetBool(AnimParams.IsCharging, true);
                break;
            case PlayerState.Dead:
                _animator.ResetTrigger(AnimParams.Dodge);
                _animator.ResetTrigger(AnimParams.Damaged);
                _animator.SetBool(AnimParams.IsCharging, false);
                _animator.SetTrigger(AnimParams.Dead);
                break;
            case PlayerState.Damaged:
                _animator.SetTrigger(AnimParams.Damaged);
                break;
            case PlayerState.Down:
                _animator.SetTrigger(AnimParams.Down);
                break;
        }

        if (oldState == PlayerState.Charging)
        {
            _animator.SetBool(AnimParams.IsCharging, false);
        }
    }

    private void OnModeChanged(PlayerMode newMode)
    {
        // 回避は現在のモーションのまま完了させる。バージョンも維持して終了通知を受け取る。
        // モードの見た目の反映は回避終了・中断時まで保留する。
        if (_stateManager.IsDodging())
        {
            _modeChangePendingDuringDodge = true;
            return;
        }

        ApplyModeChange(newMode, false);
    }

    /// <summary>
    /// モード変更をアニメーションに反映する。
    /// 通常の切替と、回避中に保留した切替の両方から呼ぶ。
    /// </summary>
    /// <param name="newMode">反映するモード</param>
    /// <param name="isDeferred">回避終了時に保留分を反映する場合は true</param>
    private void ApplyModeChange(PlayerMode newMode, bool isDeferred)
    {
        // 切替前の攻撃・切替トリガーが、切替後のモーションへ混入しないようにする。
        CombatAnimationVersion++;
        _animator.ResetTrigger(AnimParams.Attack);
        _animator.ResetTrigger(AnimParams.ModeChange);
        ApplyLockedOnAnimationParameter(newMode);

        // 次の場合は、雷神切替の演出を再生せずに即座に反映する。
        // ・Thunder→Warrior：もともと演出がない
        // ・保留分の反映：ModeChanging 状態ではないため、演出完了通知
        //   （AnimEvent_ModeChangeComplete）を受け取れない
        if (newMode == PlayerMode.Warrior || isDeferred)
        {
            _animator.SetInteger(AnimParams.PlayerMode, (int)newMode);

            // 被弾・ダウン・死亡へ移った場合は、そちらのモーションを優先する。
            if (_stateManager.CurrentState is PlayerState.Idle or PlayerState.ModeChanging)
                MoveCrossFade();

            OnModeChangeComplete?.Invoke();
            return;
        }

        // 直接遷移するためトリガーは残さない。PlayerModeは演出完了時に更新する。
        _animator.CrossFadeInFixedTime(AnimParams.ModeChangeToThunder, 0.1f, 0);
    }

    private void ApplyLockedOnAnimationParameter(PlayerMode mode)
    {
        _animator.SetBool(AnimParams.IsLockedOn, _isLockedOn && mode != PlayerMode.Thunder);
    }
}
