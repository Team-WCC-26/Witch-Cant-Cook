using System.Collections;
using UnityEngine;

[RequireComponent(typeof(CatchableObj))]
public class IngredientDamageController : MonoBehaviour
{
    private static readonly float DamageThresholdRatio = 0.3f;
    public static float MaxThrowSpeed { get; private set; } = 0;
    private static float MinDamageSpeed => MaxThrowSpeed * DamageThresholdRatio;

    [SerializeField] private CatchableObj catchable;
    [SerializeField] private string playerTag = "Player";

    private float impactSpeed;
    private Vector3 impactVelocity;
    private IngredientStat stat;
    private bool canDamage = true;
    private Coroutine damageRestoreCoroutine;
    private string throwerPlayerId;
    private int damage => stat.damage;
    // Cutting removes the mushroom's harmful bounce, including ordinary physics contacts.
    // Check the marker regardless of its enabled state; preparation disables trait components.
    private bool IsCutMushroom => TryGetComponent<IngredientMushroom>(out _) &&
        TryGetComponent(out IngredientReaction reaction) && reaction.IsActionCompleted(IngredientAction.Cut);

    #region Unity Callbacks
    private void Awake()
    {
        if (catchable == null) catchable = GetComponent<CatchableObj>();
        catchable.Thrown += ArmThrowDamage;
        catchable.OnPicked += ClearThrowDamage;
        catchable.OnDropped += ClearThrowDamage;
    }

    private void OnDestroy()
    {
        if (catchable == null) return;
        catchable.Thrown -= ArmThrowDamage;
        catchable.OnPicked -= ClearThrowDamage;
        catchable.OnDropped -= ClearThrowDamage;
    }

    private void FixedUpdate()
    {
        impactVelocity = catchable.LinearVelocity;
        impactSpeed = impactVelocity.magnitude;
    }

    private void OnCollisionEnter(Collision collision)
    {
        if (catchable.TryGetComponent(out IngredientTraitBounce bounce) && bounce.IsSimulating) return;
        string attackerId = throwerPlayerId;
        if (collision.collider.GetComponentInParent<PlayerBrain>()?.PlayerId != attackerId)
            ClearThrowDamage();
        if (!canDamage || IsCutMushroom) return;
        if (!collision.gameObject.CompareTag(playerTag)) return;
        PlayerBrain brain = collision.gameObject.GetComponentInParent<PlayerBrain>();
        if (brain == null || brain.StateResolver is not LocalPlayerStateResolver) return;
        if (stat == null) SetIngredinetStat();
        if (stat == null) return;
        if (MaxThrowSpeed == 0) MaxThrowSpeed = brain.ThrowForce;

        brain.Health.TakeDamage(CalculateDamage(), IsOtherPlayer(attackerId, brain));
        if (impactSpeed > MinDamageSpeed)
            ApplyKnockback(brain);
    }

    private void OnDisable()
    {
        if (damageRestoreCoroutine != null)
        {
            StopCoroutine(damageRestoreCoroutine);
            damageRestoreCoroutine = null;
        }

        canDamage = true;
        ClearThrowDamage();
    }
    #endregion

    public void ApplyScriptedImpact(PlayerBrain brain, Vector3 incomingVelocity)
    {
        if (!canDamage || IsCutMushroom || brain == null || brain.StateResolver is not LocalPlayerStateResolver) return;
        if (stat == null) SetIngredinetStat();
        if (stat == null) return;
        if (MaxThrowSpeed == 0) MaxThrowSpeed = brain.ThrowForce;
        impactVelocity = incomingVelocity;
        impactSpeed = incomingVelocity.magnitude;
        brain.Health.TakeDamage(CalculateDamage(), IsOtherPlayer(throwerPlayerId, brain));
        ClearThrowDamage();
        if (impactSpeed > MinDamageSpeed)
            ApplyKnockback(brain);
    }

    private void ApplyKnockback(PlayerBrain victim)
    {
        RoleSelectionUI.RoleCard attackerRole = catchable.LastHolderPlayerId != victim.PlayerId
            ? catchable.ThrowerRole : null;
        victim.ActionController.Movement.ApplyHitKnockback(impactVelocity, victim.KnockbackSpeed, attackerRole);
    }

    private void ArmThrowDamage(Vector3 velocity)
    {
        throwerPlayerId = velocity.sqrMagnitude > 0f ? catchable.LastHolderPlayerId : null;
    }

    private void ClearThrowDamage() => throwerPlayerId = null;

    private static bool IsOtherPlayer(string attackerId, PlayerBrain victim) =>
        !string.IsNullOrEmpty(attackerId) && attackerId != victim.PlayerId;

    // 지정된 시간 동안 재료의 충돌 피해를 비활성화한다.
    public void DisableDamageFor(float duration)
    {
        if (damageRestoreCoroutine != null)
            StopCoroutine(damageRestoreCoroutine);

        canDamage = false;
        damageRestoreCoroutine = StartCoroutine(RestoreDamageRoutine(duration));
    }

    // 대기 시간이 지나면 재료의 충돌 피해를 다시 활성화한다.
    private IEnumerator RestoreDamageRoutine(float duration)
    {
        yield return new WaitForSeconds(duration);
        canDamage = true;
        damageRestoreCoroutine = null;
    }

    private void SetIngredinetStat()
    {
        if (catchable.Data is not Ingredient ingredient) return;
        stat = DataManager.Instance.GetIngredientStat().GetData(ingredient.statID);
    }

    private int CalculateDamage()
    {
        if (impactSpeed <= MinDamageSpeed) return 0;
        return Mathf.RoundToInt(damage * impactSpeed / MaxThrowSpeed);
    }
}
