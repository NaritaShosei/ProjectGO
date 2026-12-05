using Cysharp.Threading.Tasks;
using System;
using UnityEngine;
using static EnemyRuntimeContext;

// NOTE:
// モブ敵のの基底クラスとして作成
// ・感電する
// ・鎧を登録できる
// ※鎧が残っているかはEnemyTypeで判定
// ※鎧持ちでも感電する

public class MobEnemy : Enemy, IFormationParticipant, IInitialTurnGate
{
    public override IEnemyConditionController ConditionController { get => _conditionController; }

    // Armor登録を外部（UI等）に通知するイベント
    // 購読者はIArmorHealth越しにHP変化・破壊を受け取る
    public event Action<IArmorHealth> OnArmorRegistered;

    /// <summary>
    /// 現在有効な鎧を取得する。
    /// UIなどがOnArmorRegisteredの発火後に購読した場合の同期に使用する。
    /// </summary>
    public bool TryGetActiveArmor(out IArmorHealth armor)
    {
        armor = ActiveArmor;
        return armor != null;
    }

    /// <summary>
    /// Mobのroot直下に固定されたゲージ表示用Transformを返す。
    /// 初期位置だけTargetCenterに合わせ、Animator配下のモーションには追従させない。
    /// </summary>
    public Transform GetUIAnchor()
    {
        if (_uiAnchor != null) return _uiAnchor;

        Debug.LogWarning($"{name}: UIAnchorが未設定です。TargetCenterを使用します。", this);
        return GetTargetCenter();
    }

    // ─── IFormationParticipant ───────────────────────────────────────────
    public int EnemyId => GetInstanceID();
    public float CombatPower => _data != null ? _data.CombatPower : 0f;
    public int FormationSlotCost => 1;
    // _contextはInit後に生成されるためnullチェックが必要
    public bool IsInAttackCooldown => _context != null && _context.AttackCooldownRemaining > 0f;



    public override void Init()
    {
        //Init()が毎回呼ばれる形になっているので一回初期化したらリターン
        if (IsInitialized) return;

        base.Init();

        _context = new EnemyRuntimeContext();
        _runner = new EnemyBehaviourRunner(this);
        _state = new EnemyStateContext();

        _conditionController = new EnemyConditionController(this);

        var initCtx = new BehaviourInitContext(this, _data, _playerTransform, _context, _enemyAnimator, _state);

        RegisterBehaviours(initCtx);

        // 鎧登録　データがなければ裸
        if (_armor != null)
        {
            _armor.Init(this);
            _armor.OnBroken += BreakArmor;
            // Init()後に発火することで購読者がOnHealthChangedを安全に受け取れる

        }
        //一回だけで大丈夫な初期化処理と、スポーン毎に初期化が必要な処理が混ざってる？
    }

    /// <summary>
    /// ObjectPoolから再利用する際の初期化。SetActive(true)直後に呼ぶこと。
    /// </summary>
    public override void ReInitialize(Vector3 spawnPosition)
    {
        base.ReInitialize(spawnPosition);

        ResetArmor();

        ResetRuntime();

        // 初回旋回が終わるまで攻撃を待機
        _turn?.ResetForSpawn();
        _waitForInitialTurn = true;
        _hasCompletedInitialTurn = false;

        _conditionController.ApplyImmediate(new SpawnCondition());

        // TODO: _stats.ResetHP() — EnemyStatsにリセットメソッドが追加されたら呼ぶ
        // TODO: 鎧のリセット（ArmorStats）
        // TODO: アタッカースロットの再取得
    }

    public override void OnRegisteredToFormation()
    {
        bool hasAttackPatterns = _data.AttackPatterns != null && _data.AttackPatterns.Count > 0;
        if (_attack != null && hasAttackPatterns)
        {
            _services.AttackerSlot.TryAcquire(Id, 1);
        }
    }

    public override void TakeDamage(DamageContext context)
    {
        if (_isDead || !CanTakeDamage) { return; }

        int damage = DamageSystem.CalculateDamage(context, _defenceContext);

        //ダメージ表示用に総ダメージを保存
        int showDamage = damage;

        bool armorWasAlive = _defenceContext.EnemyType == EnemyDefenceType.Armor;

        // 弱点ヒットは生身かつ雷神モード攻撃時に有効
        bool isWeakPoint = (!armorWasAlive
            && _defenceContext.EnemyType == EnemyDefenceType.Flesh
            && context.PlayerMode == PlayerMode.Thunder)
            //鎧かつ闘神モードの時に有効
            || (armorWasAlive && context.PlayerMode == PlayerMode.Warrior);

        // ストーンリングは鎧破壊で即死し、UIの購読が解除されるため、
        // 鎧・HPへのダメージ適用より先に今回のダメージを表示する。
        InvokeOnDamageDealt(showDamage, isWeakPoint, context.IsCritical, context.IsLightningDamage);

        // 鎧がダメージを肩代わり
        if (armorWasAlive)
        {
            if (_armor != null) damage = Mathf.FloorToInt(_armor.AbsorbDamageAndReturnExcess(damage));
        }

        bool isArmorBreak = armorWasAlive && _defenceContext.EnemyType == EnemyDefenceType.Flesh;

        // 鎧に当たったか（鎧が生きていて、かつ鎧破壊が起きていない = 鎧が生き残った）
        bool isArmorHit = armorWasAlive && !isArmorBreak;

        //ヒットエフェクトの通知
        InvokeOnHitEffect(
            new HitEffectContext
            {
                Position = transform.position,
                PlayerMode = context.PlayerMode,
                IsArmorHit = isArmorHit,
                IsArmorBreak = isArmorBreak
            });

        //超過ダメージを生身に流す
        _stats.TakeDamage(damage);

        bool willKill = _stats.CurrentHealth <= 0;

        // -------- HitResult通知 --------
        context.OnHitResult?.Invoke(
            new HitResult
            {
                IsKill = willKill,
                IsArmorBreak = isArmorBreak,
                IsWeakPoint = isWeakPoint,
                IsArmorHit = isArmorHit,
            });

        if (!willKill) InvokeOnDamaged();

        // -------- 追加効果 --------
        ApplyAdditionalEffects(context, isArmorBreak);
    }

    public override void OnConditionInterrupt()
    {
        _runner.ForceExitAction();
    }

    /// <summary>スポーン終了</summary>
    public override void HandleSpawnEnd()
    {
        _conditionController.FinishCondition(ConditionType.Spawn);
    }

    /// <summary>
    /// Golmeのために追加
    /// Armorを再利用、再生成した後にOnBrokenイベントの再登録
    /// </summary>
    public void RebindArmor()
    {
        if (_armor == null)
        {
            return;
        }
        _armor.OnBroken -= BreakArmor;
        _armor.OnBroken += BreakArmor;
    }

    /// <summary>
    /// 初回旋回が完了しているか確認する
    /// </summary>
    public bool CanStartAttack()
    {
        // 初回旋回の待機が不要なら攻撃可能
        if (!_waitForInitialTurn) return true;

        // Turnが存在しない場合は待機させない
        if (_turn == null)
        {
            return true;
        }
        // Turnが一度でも旋回完了になったら、その状態を保持する
        if (_turn.IsFacingPlayer)
        {
            _hasCompletedInitialTurn = true;
        }

        // プレイヤー方向を向いていなければ待機
        return _hasCompletedInitialTurn;
    }

    /// <summary>
    /// 初回攻撃が実際に開始されたときに呼び出す。
    /// </summary>
    public void NotifyAttackStarted()
    {
        if (!_waitForInitialTurn) return;

        // 攻撃開始時に初回旋回の待機を解除
        _waitForInitialTurn = false;
    }


    /// <summary>
    /// 現在有効な鎧を返す。サブクラスが独自の防御システム（盾など）を持つ場合はオーバーライドする。
    /// </summary>
    protected virtual IArmorHealth ActiveArmor =>
        (_armor != null && _defenceContext.EnemyType == EnemyDefenceType.Armor) ? _armor : null;

    // Armorの登録
    [SerializeField] protected MobArmor _armor;

    protected EnemyBehaviourRunner _runner;
    protected MeleeAttackBehaviour _attack;
    protected TurnBehaviour _turn;
    protected BarkBehaviour _bark;

    protected float AttackCooldownRemaining
    {
        get => _context.AttackCooldownRemaining;
        set => _context.AttackCooldownRemaining = value;
    }

    protected override void RefreshDataDependents()
    {
        base.RefreshDataDependents();
        _runner.RefreshData(_data);
    }

    protected void InvokeArmorRegistered()
    {
        var armor = ActiveArmor;
        if (armor == null)
        {
            return;
        }

        OnArmorRegistered?.Invoke(armor);
    }

    [SerializeField, Tooltip("root直下に配置するゲージUI用の固定Transform")]
    private Transform _uiAnchor;

    [Header("Armor Break Knockback")]
    [SerializeField, Tooltip("アーマー破壊時のノックバックパワー")] private float _armorBreakKnockbackPower = 5f;
    [SerializeField, Tooltip("アーマー破壊時の垂直初速")] private float _armorBreakKnockbackUpward = 0f;

    // 初回旋回が一度でも完了したか
    private bool _hasCompletedInitialTurn;

    private EnemyRuntimeContext _context;
    private EnemyStateContext _state;
    private EnemyConditionController _conditionController;
    private BehaviourInitContext _initCtx;

    protected override void OnDestroy()
    {
        base.OnDestroy();
        if (_armor != null) _armor.OnBroken -= BreakArmor;

        // BarkBehaviourのイベント購読を解除する
        _bark?.Dispose();
        // MeleeAttackBehaviourのイベント購読を解除する
        _attack?.Dispose();
        if (_attack != null) _attack.OnAttackFinished -= HandleAttackFinished;
    }

    protected override void UpdateEnemy(float deltaTime)
    {
        if (_runner == null || _conditionController == null) { return; }

        // 攻撃クールダウンをTimeScale反映済みdeltaTimeで進める
        // Behaviourの実行状態に関わらず毎フレーム減算する
        if (_context.AttackCooldownRemaining > 0f)
        {
            _context.AttackCooldownRemaining -= deltaTime;
            if (_context.AttackCooldownRemaining < 0f) _context.AttackCooldownRemaining = 0f;
        }

        // スロット保持中にパターン未選択なら再選択する
        // スポーン時取得失敗後の再取得・攻撃終了後の再選択をここで一括処理する
        if (_services.AttackerSlot != null && _services.AttackerSlot.IsAcquired(Id) && _context.SelectedPattern == null)
        {
            _context.SelectedPattern = SelectPattern();
        }

        _conditionController.Tick(deltaTime);
        if (_conditionController.BlocksAction) { return; }
        _runner.Tick(deltaTime);
    }

    /// <summary>
    /// 現在選択されている攻撃パターンを解除する。
    /// </summary>
    protected void ClearSelectedPattern()
    {
        _context.SelectedPattern = null;
    }

    /// <summary>
    /// スロット解放・Behaviourの停止を行う。
    /// 死亡時と将来のプール返却時の両方から呼ぶ想定。
    /// </summary>
    protected virtual void OnDespawn()
    {
        _runner?.ForceExitAction();
        _attack?.ReleaseSlot();
    }

    protected override void OnDeathInternal()
    {
        OnDespawn();

        // SetDead() と物理ノックバックを DeadCondition に委譲する
        // ApplyImmediate を使い ConditionController 管理下に置く（Clear() でキャンセル可能にするため）
        _conditionController.ApplyImmediate(new DeadCondition(_lastHitDirection, _data, destroyCancellationToken));

        base.OnDeathInternal();
    }

    protected virtual void RegisterBehaviours(BehaviourInitContext initCtx)
    {
        _initCtx = initCtx;

        // TurnProfileが未設定の場合は警告を出してTurnを登録しない
        if (_turnProfile == null)
        {
            Debug.LogWarning($"{nameof(MobEnemy)}: TurnProfileが未設定です。Turnは無効になります。");
        }
        else
        {
            _turn = new TurnBehaviour(_turnProfile);
            _turn.Init(initCtx);
            _runner.RegisterTurn(_turn);
        }

        // AttackerSlotが未設定の場合は警告を出してAttackを登録しない
        if (_services.AttackerSlot == null)
        {
            Debug.LogWarning($"{nameof(MobEnemy)}: AttackerSlotが未注入です。Attackは無効になります。");
        }
        else
        {
            _attack = new MeleeAttackBehaviour(_services, _animator, _distanceProfile);
            _attack.Init(initCtx);
            _attack.OnAttackFinished += HandleAttackFinished;
            _runner.Register(_attack);

            // BarkをattackerSlotブロック内に移動（nullチェック済みの範囲で登録）
            // distanceProfileがない場合はBarkも登録しない
            if (_distanceProfile != null)
            {
                _bark = new BarkBehaviour(_distanceProfile, _services, _data.BarkChance);
                _bark.Init(initCtx);
                _runner.Register(_bark);
            }
        }

        // DistanceProfileが未設定の場合は警告を出してMove・Bark・Roamを登録しない
        if (_distanceProfile == null)
        {
            Debug.LogWarning($"{nameof(MobEnemy)}: DistanceProfileが未設定です。Approach・Bark・Roamは無効になります。");
        }
        else
        {
            var move = new ApproachBehaviour(_distanceProfile, _services);
            move.Init(initCtx);
            _runner.Register(move);

            var retreat = new RetreatBehaviour(_distanceProfile, _services);
            retreat.Init(initCtx);
            _runner.Register(retreat);

            var roam = new RoamBehaviour(
                _distanceProfile,
                _services,
                dir => _turn?.SetOverrideDirection(dir)
            );
            roam.Init(initCtx);
            _runner.Register(roam);

        }
        var idle = new IdleBehaviour();
        idle.Init(initCtx);
        _runner.Register(idle);
    }

    private void HandleAttackFinished()
    {
        if (!ShouldApplyPostAttackStun()) return;

        // サブクラス固有の追加処理
        OnBeforePostAttackStun();

        float stunDuration = _context.PendingRetreat.RecoveryRemaining;
        if (stunDuration > 0f)
        {
            var stun = new PostAttackStunBehaviour(stunDuration, OnPostAttackStunExit);
            stun.Init(_initCtx);
            _runner.ForceBehaviour(stun);
        }
        else
        {
            // 硬直がない場合も、その場で後退要否を判定しておく
            OnPostAttackStunExit();
        }
    }

    /// <summary>PostAttackStunBehaviour
    /// 攻撃後の硬直を適用するかどうか。falseならHandleAttackFinishedは何もしない。
    /// </summary>
    protected virtual bool ShouldApplyPostAttackStun() => true;

    /// <summary>
    /// 硬直開始直前に呼ばれるフック。サブクラス固有の付随処理（ログ・向き固定など）用。
    /// </summary>
    protected virtual void OnBeforePostAttackStun() { }

    /// <summary>
    /// 硬直終了時（またはstunDuration=0で即時）に呼ばれるフック。
    /// </summary>
    protected virtual void OnPostAttackStunExit()
    {
        ConsumeRetreatIfUnnecessary();
    }

    // スポーン後、初回旋回が完了するまで攻撃を待機する
    private bool _waitForInitialTurn;

    /// <summary>
    /// 硬直明けの時点ですでにRetreatDistance以上離れている場合、
    /// 後退リクエストを消費する（放置するとApproach後に不要な後退が発生するため）
    /// </summary>
    private void ConsumeRetreatIfUnnecessary()
    {
        if (!_context.PendingRetreat.Enabled) return;
        if (_playerTransform == null) return;

        Vector3 delta = transform.position - _playerTransform.position;
        delta.y = 0f;
        float sqrDist = delta.sqrMagnitude;
        float retreatDist = _context.PendingRetreat.RetreatDistance;

        if (sqrDist >= retreatDist * retreatDist)
        {
            _context.PendingRetreat = RetreatRequest.None;
        }
    }

    /// <summary>
    /// アーマーの初期化
    /// </summary>
    private void ResetArmor()
    {
        //鎧の初期化
        if (_armor != null)
        {
            // プール返却前のHP・破壊状態を残さず、実体を先に完全復元する。
            _armor.Restore();
            _defenceContext.EnemyType = EnemyDefenceType.Armor;

            _armor.OnBroken -= BreakArmor;
            _armor.OnBroken += BreakArmor;
            InvokeArmorRegistered();
        }
        else
        {
            _defenceContext.EnemyType = EnemyDefenceType.Flesh;
        }
    }

    private void ResetRuntime()
    {
        // RuntimeContextをリセットする
        _context?.Reset();

        // Conditionをすべてクリアする
        _conditionController?.Clear();

        // BehaviourRunnerを初期状態に戻す
        _runner?.Reset();

        bool hasAttackPatterns = _data.AttackPatterns != null && _data.AttackPatterns.Count > 0;

        // スロット取得はスポーン毎に必要（Init時ではなくReInitialize毎に試行する）
        if (_attack != null && _services.AttackerSlot != null && hasAttackPatterns)
        {
            // スポーン時にスロット取得を試みる
            // 満杯の場合は OnSlotReleased イベントで再試行される
            _services.AttackerSlot.TryAcquire(Id, 1);
        }
    }

    /// <summary>
    /// 鎧破壊時の処理
    /// </summary>
    private void BreakArmor()
    {
        _defenceContext.EnemyType = EnemyDefenceType.Flesh;
        _armor.OnBroken -= BreakArmor;
        InvokeOnArmorBroken();
    }

    /// <summary>
    /// AttackPatternsリストからランダムに1つ選択する
    /// </summary>
    protected virtual EnemyAttackPattern SelectPattern()
    {
        if (_data.AttackPatterns == null || _data.AttackPatterns.Count == 0) return null;
        return _data.AttackPatterns[UnityEngine.Random.Range(0, _data.AttackPatterns.Count)];
    }

    /// <summary>
    /// 0〜1の確率値に対してランダム判定を行う
    /// </summary>
    private bool CheckProbability(float probability)
    {
        return UnityEngine.Random.value < probability;
    }

    /// <summary>
    /// KnockbackContext.Power からノックバックレベルを決定する
    /// </summary>
    /// <returns>Hit / Small / Large</returns>
    private KnockbackLevel DetermineKnockbackLevel(float power)
    {
        if (power <= _data.KnockbackHitThreshold) return KnockbackLevel.Hit;
        if (power >= _data.KnockbackLargeThreshold) return KnockbackLevel.Large;
        return KnockbackLevel.Small;
    }

    /// <summary>
    ///  ダメージ後の追加効果を適用する
    /// （ノックバック・感電など）
    /// </summary>
    /// <param name="context"></param>
    /// <param name="isArmorBreak">鎧破壊が発生したか</param>
    protected virtual void ApplyAdditionalEffects(DamageContext context, bool? isArmorBreak = null )
    {
        if (isArmorBreak == true)
        {
            // 鎧破壊時は専用のノックバックを適用
            ApplyArmorBreakKnockback(context);
        }
        else
        {
            ApplyKnockback(context);

        }
        ApplyElectricShock(context);
    }

    /// <summary>
    /// ノックバックを適用する
    /// </summary>
    protected void ApplyKnockback(DamageContext context)
    {
        if (!CanReceiveCondition || context.Knockback == null) return;

        KnockbackContext temp = (KnockbackContext)context.Knockback;

        _lastHitDirection = temp.Direction;

        KnockbackLevel knockbackLevel = DetermineKnockbackLevel(temp.Power);

        _conditionController.ApplyCondition(
            new KnockbackCondition(
                temp,
                knockbackLevel,
                _data.KnockbackStunDuration,
                _data.KnockbackDeceleration));
    }

    /// <summary>
    /// 鎧破壊時の強いノックバックを適応する
    /// </summary>
    /// <param name="context"></param>
    protected void ApplyArmorBreakKnockback(DamageContext context)
    {
        if (!CanReceiveCondition) return;

        //攻撃方向の引継ぎ
        Vector3 direction;

        if (context.Knockback.HasValue)
        {
            direction = context.Knockback.Value.Direction;
        }
        else if (_playerTransform != null)
        {
            direction = (transform.position - _playerTransform.position).normalized;
        }
        else
        {
            // プレイヤー情報が取得できない場合は後方を向く
            direction = -transform.forward;
        }

        //鎧破壊時のノックバックを生成
        KnockbackContext knockbackContext = new KnockbackContext
        {
            Direction = direction,
            Power = _armorBreakKnockbackPower,
            Upward = _armorBreakKnockbackUpward
        };

        _lastHitDirection = direction;

        //鎧破壊時はかならずLevelをLargeにする
        _conditionController.ApplyCondition(
            new KnockbackCondition(
            knockbackContext,
            KnockbackLevel.Large,
            _data.KnockbackStunDuration,
            _data.KnockbackDeceleration));
    }

    /// <summary>
    /// 感電抽選を行い、成功時は感電状態を付与する
    /// </summary>
    protected void ApplyElectricShock(DamageContext context)
    {
        if (!CanReceiveCondition) return;

        if (!CheckProbability(context.ElectricShock.GrantEffectProbability))
        {
            return;
        }

        _conditionController.ApplyCondition(
            new ElectrifiedCondition(context.ElectricShock.DurationEffect, enemyIsBoss: false));

        this.ActivateShockDebuff().Forget();
    }

#if UNITY_EDITOR
    // Attacker取得中の敵の頭上にマーカーを常時表示する
    private void OnDrawGizmos()
    {
        if (!Application.isPlaying) return;
        if (_services.AttackerSlot == null) return;
        if (!_services.AttackerSlot.IsAcquired(Id)) return;

        Gizmos.color = Color.yellow;
        Gizmos.DrawSphere(transform.position + Vector3.up * 2.5f, 0.2f);
    }

    // デバッグ用にシーンビューで球体を描く
    private void OnDrawGizmosSelected()
    {
        if (_data == null) return;
        var pattern = _data.AttackPatterns?.Count > 0 ? _data.AttackPatterns[0] : null;
        if (pattern == null) return;

        Gizmos.color = Color.red;
        // TODO: Debug用機能なので、優先度低い
        // TODO: 当たり判定の中心がtransform.forwardのためずれてしまう。
        // TODO: 自分が向いている方向を取得して反映しなければいけない
        Gizmos.DrawWireSphere(transform.position + transform.forward * pattern.AttackRange, pattern.AttackRadius);
    }
#endif
}
