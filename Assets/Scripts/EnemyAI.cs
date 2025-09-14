using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

[RequireComponent(typeof(Collider2D), typeof(Animator), typeof(SpriteRenderer))]
public class EnemyAI : MonoBehaviour
{
    [Header("Movement")]
    public float moveSpeed = 3f;
    public float detectionRange = 6f;
    public float recalcInterval = 1f;

    [Header("Collision Points")]
    public GameObject headPoint;
    public GameObject feetPoint;

    [Header("Collision Damage")]
    public float collisionDistance = 0.5f;
    public int collisionDamage = 15;
    public float collisionCooldown = 1f;

    // --- NEW: scaling clamp to keep things sane at high levels ---
    [Header("Difficulty Scaling (per level)")]
    [Tooltip("Minimum seconds between re-pathing after scaling is applied.")]
    public float minRecalcInterval = 0.40f;
    [Tooltip("Max multiplier applied to movement speed by difficulty curve.")]
    public float maxSpeedScale = 1.8f;
    [Tooltip("Max multiplier applied to detection range by difficulty curve.")]
    public float maxRangeScale = 2.0f;
    [Tooltip("Max multiplier applied to collision damage by difficulty curve.")]
    public float maxDamageScale = 3.0f;

    private Animator m_animator;
    private SpriteRenderer m_spriteRenderer;
    private Vector3 lastDirection = Vector3.zero;

    private bool isDamaging = false;
    private List<Vector2Int> path;
    private int pathIdx;
    private float nextRecalc;
    private Vector3 wanderTarget;

    // --- ROLE COORDINATION ---
    private EnemyRole role = EnemyRole.Chaser; // default until EnemyManager assigns
    [Header("Coordination Targets")]
    [Tooltip("Base radius around the player used for flanking ring.")]
    public float flankRadius = 1.6f;

    void OnEnable()
    {
        if (EnemyManager.Instance) EnemyManager.Instance.Register(this);
    }

    void OnDisable()
    {
        if (EnemyManager.Instance) EnemyManager.Instance.Unregister(this);
    }

    /// <summary>Called by EnemyManager to change this enemy's role.</summary>
    public void SetRole(EnemyRole r)
    {
        role = r;
        nextRecalc = 0f; // force a fresh path soon
    }

    void Start()
    {
        m_animator = GetComponent<Animator>();
        m_spriteRenderer = GetComponent<SpriteRenderer>();

        if (headPoint == null || feetPoint == null)
        {
            Debug.LogError("EnemyAI on " + gameObject.name + " is missing Head or Feet point references!");
            this.enabled = false;
            return;
        }

        // --- NEW: Apply per-level difficulty scaling ONCE when the enemy spawns ---
        float d = (GameManager.Instance != null) ? GameManager.Instance.Difficulty : 1f;
        // Map difficulty (1..∞) into 0..1 for smooth lerps up to your chosen caps
        float t = Mathf.Clamp01((d - 1f) / 4f); // gentle ramp; expand/shrink as you like
        moveSpeed *= Mathf.Lerp(1f, maxSpeedScale, t);
        detectionRange *= Mathf.Lerp(1f, maxRangeScale, t);
        collisionDamage = Mathf.RoundToInt(collisionDamage * Mathf.Lerp(1f, maxDamageScale, t));
        recalcInterval = Mathf.Max(minRecalcInterval, recalcInterval - 0.1f * (d - 1f));

        StartCoroutine(DelayedStart());
    }

    private IEnumerator DelayedStart()
    {
        while (DungeonGenerator.Instance == null || DungeonGenerator.grid == null)
        {
            yield return null;
        }
        PickWanderTarget();
    }

    void Update()
    {
        if (PlayerController.Instance == null || DungeonGenerator.Instance == null)
        {
            return;
        }

        float distToPlayer = Vector3.Distance(transform.position, PlayerController.Instance.transform.position);
        if (distToPlayer <= detectionRange)
        {
            if (Time.time >= nextRecalc)
            {
                RecalculatePath();
                nextRecalc = Time.time + recalcInterval;
            }
            FollowPath();
        }
        else
        {
            // Force wandering when player is out of range
            path = null;

            if (wanderTarget == Vector3.zero || Vector3.Distance(transform.position, wanderTarget) < 0.2f)
                PickWanderTarget();
            MoveTowards(wanderTarget);
        }

        if (!isDamaging && distToPlayer <= collisionDistance)
            StartCoroutine(DealCollisionDamage());
    }

    private IEnumerator DealCollisionDamage()
    {
        isDamaging = true;
        m_animator.SetTrigger("Attack");
        PlayerController.Instance.GetComponent<PlayerHealth>().TakeDamage(collisionDamage);
        yield return new WaitForSeconds(collisionCooldown);
        isDamaging = false;
    }

    void PickWanderTarget()
    {
        int w = DungeonGenerator.grid.GetLength(0);
        int h = DungeonGenerator.grid.GetLength(1);
        Vector2Int rnd;
        int attempts = 0;
        do
        {
            attempts++;
            rnd = new Vector2Int(Random.Range(0, w), Random.Range(0, h));
            if (attempts > 50)
            {
                Debug.LogWarning("Could not find a valid wander target for " + gameObject.name);
                return;
            }
            ;
        }
        while (!CanMoveTo(new Vector3(rnd.x, rnd.y, 0)));

        wanderTarget = new Vector3(rnd.x, rnd.y, transform.position.z);
    }

    void RecalculatePath()
    {
        // Start from current grid cell
        Vector2Int start = new Vector2Int(
            Mathf.RoundToInt(transform.position.x),
            Mathf.RoundToInt(transform.position.y)
        );

        // Derive a goal around the player based on our assigned role
        Vector3 p = PlayerController.Instance.transform.position;
        Vector3 toEnemy = (transform.position - p);
        if (toEnemy.sqrMagnitude < 0.0001f) toEnemy = Vector3.right; // avoid zero
        toEnemy.Normalize();

        // Left/right perpendiculars around the player
        Vector3 left = new Vector3(-toEnemy.y, toEnemy.x, 0f);
        Vector3 right = new Vector3(toEnemy.y, -toEnemy.x, 0f);

        // Pick a ring position based on role
        float r = flankRadius;
        Vector3 goalWorld =
            role == EnemyRole.Chaser ? p :
            role == EnemyRole.FlankerLeft ? p + left * r :
            role == EnemyRole.FlankerRight ? p + right * r :
            role == EnemyRole.Rear ? p + toEnemy * (r + 0.2f) :
            /* Blocker */                   p - toEnemy * (r - 0.4f);

        // Convert to grid and pathfind
        Vector2Int goal = new Vector2Int(Mathf.RoundToInt(goalWorld.x), Mathf.RoundToInt(goalWorld.y));

        // Uses your Dijkstra with 2-tile clearance + diagonal clipping prevention
        path = Pathfinding.Dijkstra(DungeonGenerator.grid, start, goal); // :contentReference[oaicite:3]{index=3}:contentReference[oaicite:4]{index=4}
        pathIdx = 0;
    }


    void FollowPath()
    {
        if (path == null || pathIdx >= path.Count)
        {
            m_animator.SetInteger("AnimState", 0);
            return;
        }
        Vector3 dest = new Vector3(path[pathIdx].x, path[pathIdx].y, transform.position.z);
        if (MoveTowards(dest))
            pathIdx++;
    }

    bool MoveTowards(Vector3 dest)
    {
        Vector3 dir = (dest - transform.position).normalized;

        if (dir.magnitude > 0.1f)
        {
            lastDirection = dir;
            m_animator.SetInteger("AnimState", 2);
        }
        else
        {
            m_animator.SetInteger("AnimState", 0);
        }

        if (lastDirection.x > 0) m_spriteRenderer.flipX = true;
        else if (lastDirection.x < 0) m_spriteRenderer.flipX = false;

        Vector3 proposedPos = transform.position + dir * moveSpeed * Time.deltaTime;

        if (CanMoveTo(proposedPos))
        {
            transform.position = proposedPos;
        }
        else
        {
            if (path != null && path.Count > 0)
            {
                RecalculatePath();
            }
            else
            {
                PickWanderTarget();
            }
            return false;
        }

        if (Vector3.Distance(transform.position, dest) < 0.1f)
        {
            transform.position = dest;
            return true;
        }
        return false;
    }

    private bool CanMoveTo(Vector3 proposedPos)
    {
        Vector3 headOffset = headPoint.transform.position - transform.position;
        Vector3 feetOffset = feetPoint.transform.position - transform.position;

        Vector3 futureHeadPos = proposedPos + headOffset;
        Vector3 futureFeetPos = proposedPos + feetOffset;

        int headGridX = Mathf.RoundToInt(futureHeadPos.x);
        int headGridY = Mathf.RoundToInt(futureHeadPos.y);
        int feetGridX = Mathf.RoundToInt(futureFeetPos.x);
        int feetGridY = Mathf.RoundToInt(futureFeetPos.y);

        return DungeonGenerator.Instance.IsWalkable(headGridX, headGridY) &&
               DungeonGenerator.Instance.IsWalkable(feetGridX, feetGridY);
    }
}
