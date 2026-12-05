/// <summary>
/// 初回旋回が完了するまで攻撃を待機させるためのインターフェース
/// </summary>
public interface IInitialTurnGate
{
    /// <summary>
    /// 攻撃を開始できるか確認する
    /// </summary>
    bool CanStartAttack();

    /// <summary>
    /// 攻撃開始時に初回旋回の待機を解除する
    /// </summary>
    void NotifyAttackStarted();
}
