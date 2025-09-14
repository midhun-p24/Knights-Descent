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

    // --- Difficulty scaling ---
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

    // --- Grid helpers & body size (FEET-ONLY: 1 tile) ---
    [SerializeField, Tooltip("Tiles of vertical clearance the enemy needs. For feet-only, keep at 1.")]
    private int bodyHeightTiles = 1;

    static Vector2Int WorldToGrid(Vector3 world)
    {
        // Center-based conversion keeps consistency with +0.5f tile centers
        return new Vector2Int(Mathf.FloorToInt(world.x + 0.5f),
                              Mathf.FloorToInt(world.y + 0.5f));
    }

    static Vector3 GridToCenter(Vector2Int g, float z)
    {
        return new Vector3(g.x + 0.5f, g.y + 0.5f, z);
    }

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

        // Per-level difficulty scaling (once at spawn)
        float d = (GameManager.Instance != null) ? GameManager.Instance.Difficulty : 1f;
        float t = Mathf.Clamp01((d - 1f) / 4f);
        moveSpeed *= Mathf.Lerp(1f, maxSpeedScale, t);
        detectionRange *= Mathf.Lerp(1f, maxRangeScale, t);
        collisionDamage = Mathf.RoundToInt(collisionDamage * Mathf.Lerp(1f, maxDamageScale, t));
        recalcInterval = Mathf.Max(minRecalcInterval, recalcInterval - 0.1f * (d - 1f));

        StartCoroutine(DelayedStart());
    }

    private IEnumerator DelayedStart()
    {
        while (DungeonGenerator.Instance == null || DungeonGenerator.grid == null)
            yield return null;

        PickWanderTarget();
    }

    void Update()
    {
        if (PlayerController.Instance == null || DungeonGenerator.Instance == null)
            return;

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
        }
        while (!CanMoveTo(GridToCenter(rnd, transform.position.z)));

        wanderTarget = GridToCenter(rnd, transform.position.z);
    }

    // Pick a reachable goal (player cell or a neighbor) using FEET-only rules
    void RecalculatePath()
    {
        Vector2Int start = WorldToGrid(transform.position);
        Vector2Int goal = FindReachableGoalNearPlayer();

        if (goal.x == int.MinValue)
        {
            path = null; pathIdx = 0; return;
        }

        var newPath = Pathfinding.Dijkstra(DungeonGenerator.grid, start, goal);
        if (newPath == null || newPath.Count == 0)
        {
            path = null; pathIdx = 0; return;
        }

        newPath = SmoothPath(newPath); // optional smoothing
        int keepIdx = 0;
        if (path != null && pathIdx < path.Count)
        {
            Vector2Int curNode = path[pathIdx];
            keepIdx = Mathf.Max(0, newPath.FindIndex(n => n == curNode));
            if (keepIdx < 0) keepIdx = 0;
        }

        path = newPath;
        pathIdx = keepIdx;
    }

    Vector2Int FindReachableGoalNearPlayer()
    {
        Vector2Int playerG = WorldToGrid(PlayerController.Instance.transform.position);

        Vector2Int[] offsets = {
            new Vector2Int(0, 0),
            new Vector2Int( 1, 0), new Vector2Int(-1, 0),
            new Vector2Int( 0, 1), new Vector2Int( 0,-1),
            new Vector2Int( 1, 1), new Vector2Int( 1,-1),
            new Vector2Int(-1, 1), new Vector2Int(-1,-1),
        };

        int w = DungeonGenerator.grid.GetLength(0);
        int h = DungeonGenerator.grid.GetLength(1);

        foreach (var off in offsets)
        {
            Vector2Int c = playerG + off;
            if (c.x < 0 || c.x >= w || c.y < 0 || c.y >= h) continue;

            // FEET ONLY must be walkable
            if (DungeonGenerator.grid[c.x, c.y] == 1)
                return c;
        }
        return new Vector2Int(int.MinValue, int.MinValue);
    }

    // Compress straight segments to reduce zig-zag jitter
    List<Vector2Int> SmoothPath(List<Vector2Int> raw)
    {
        if (raw == null || raw.Count < 3) return raw;

        var smoothed = new List<Vector2Int>();
        smoothed.Add(raw[0]);

        Vector2Int lastDir = raw[1] - raw[0];
        lastDir = new Vector2Int(Mathf.Clamp(lastDir.x, -1, 1), Mathf.Clamp(lastDir.y, -1, 1));

        for (int i = 1; i < raw.Count - 1; i++)
        {
            Vector2Int dir = raw[i + 1] - raw[i];
            dir = new Vector2Int(Mathf.Clamp(dir.x, -1, 1), Mathf.Clamp(dir.y, -1, 1));
            if (dir != lastDir) smoothed.Add(raw[i]);
            lastDir = dir;
        }

        smoothed.Add(raw[raw.Count - 1]);
        return smoothed;
    }

    void FollowPath()
    {
        if (path == null || pathIdx >= path.Count)
        {
            m_animator.SetInteger("AnimState", 0);
            return;
        }

        // Optional tiny lookahead to skip redundant midpoints on straight lines
        if (pathIdx + 1 < path.Count)
        {
            var a = path[pathIdx];
            var b = path[pathIdx + 1];
            if (a.x == b.x || a.y == b.y)
            {
                // if we’re already very close to a, head straight for b
                if (Vector3.Distance(transform.position, GridToCenter(a, transform.position.z)) < 0.12f)
                    pathIdx++;
            }
        }

        Vector3 dest = GridToCenter(path[pathIdx], transform.position.z);
        if (MoveTowards(dest)) pathIdx++;
    }


    bool MoveTowards(Vector3 dest)
    {
        // Direction toward the node, clamped so we never overshoot the target this frame
        Vector3 toDest = dest - transform.position;
        float dist = toDest.magnitude;
        if (dist < 0.001f) return true;

        float step = moveSpeed * Time.deltaTime;
        Vector3 dir = toDest / dist;
        Vector3 delta = dir * Mathf.Min(step, dist); // no overshoot
        Vector3 proposed = transform.position + delta;

        // Anim / facing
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

        // Try full move; if blocked, try axis-only nudges to negotiate the corner
        if (CanMoveTo(proposed))
        {
            transform.position = proposed;
        }
        else
        {
            // X-only
            Vector3 dx = new Vector3(delta.x, 0f, 0f);
            if (Mathf.Abs(dx.x) > 0.0001f && CanMoveTo(transform.position + dx))
            {
                transform.position += dx;
            }
            else
            {
                // Y-only
                Vector3 dy = new Vector3(0f, delta.y, 0f);
                if (Mathf.Abs(dy.y) > 0.0001f && CanMoveTo(transform.position + dy))
                {
                    transform.position += dy;
                }
                else
                {
                    // Still blocked: if chasing, re-path; otherwise pick a new wander target
                    if (path != null && path.Count > 0) RecalculatePath();
                    else PickWanderTarget();
                    return false;
                }
            }
        }

        // Snap cleanly when we’re close enough (slightly larger tolerance to avoid oscillation)
        if (Vector3.Distance(transform.position, dest) < 0.18f)
        {
            transform.position = dest;
            return true;
        }
        return false;
    }


    // FEET-ONLY clearance at runtime
    private bool CanMoveTo(Vector3 proposedPos)
    {
        Vector3 feetOffset = feetPoint.transform.position - transform.position;
        Vector2Int feetGrid = WorldToGrid(proposedPos + feetOffset);

        for (int i = 0; i < bodyHeightTiles; i++)
        {
            int gx = feetGrid.x;
            int gy = feetGrid.y + i;
            if (!DungeonGenerator.Instance.IsWalkable(gx, gy))
                return false;
        }
        return true;
    }
}
