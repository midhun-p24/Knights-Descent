using System.Collections.Generic;
using UnityEngine;

public enum EnemyRole { Chaser, FlankerLeft, FlankerRight, Rear, Blocker }

/// <summary>
/// Lightweight blackboard/roster that periodically assigns roles to nearby enemies
/// so they naturally spread out and surround the player.
/// </summary>
public class EnemyManager : MonoBehaviour
{
    public static EnemyManager Instance;

    [Header("Assignment")]
    [Tooltip("How often to recompute roles for all active enemies.")]
    public float assignInterval = 1.0f;

    [Tooltip("Max enemies to coordinate (keeps cost predictable). 0 = unlimited.")]
    public int maxCoordinated = 20;

    [Tooltip("Only assign roles to enemies within this radius of the player. 0 = unlimited.")]
    public float coordinationRadius = 12f;

    private readonly List<EnemyAI> enemies = new List<EnemyAI>();
    private float nextAssignTime = 0f;

    void Awake()
    {
        if (Instance == null)
        {
            Instance = this;
            DontDestroyOnLoad(gameObject);
        }
        else
        {
            Destroy(gameObject);
        }
    }

    void Update()
    {
        if (Time.time < nextAssignTime) return;
        nextAssignTime = Time.time + Mathf.Max(0.25f, assignInterval);

        AssignRoles();
    }

    /// <summary>Called by EnemyAI in OnEnable.</summary>
    public void Register(EnemyAI ai)
    {
        if (ai != null && !enemies.Contains(ai))
            enemies.Add(ai);
    }

    /// <summary>Called by EnemyAI in OnDisable.</summary>
    public void Unregister(EnemyAI ai)
    {
        enemies.Remove(ai);
    }

    private void AssignRoles()
    {
        if (PlayerController.Instance == null || enemies.Count == 0) return;

        Vector3 p = PlayerController.Instance.transform.position;

        // Build a working list of valid/nearby enemies
        var list = new List<(EnemyAI ai, float dist)>(enemies.Count);
        foreach (var e in enemies)
        {
            if (e == null || !e.isActiveAndEnabled) continue;
            float d = Vector3.Distance(e.transform.position, p);
            if (coordinationRadius > 0f && d > coordinationRadius) continue;
            list.Add((e, d));
        }
        if (list.Count == 0) return;

        // Sort by distance so closest become Chaser/Blocker; others flank/rear
        list.Sort((a, b) => a.dist.CompareTo(b.dist));

        int limit = (maxCoordinated <= 0) ? list.Count : Mathf.Min(maxCoordinated, list.Count);

        for (int i = 0; i < limit; i++)
        {
            var ai = list[i].ai;
            EnemyRole role =
                (i == 0) ? EnemyRole.Chaser :
                (i % 5 == 1) ? EnemyRole.FlankerLeft :
                (i % 5 == 2) ? EnemyRole.FlankerRight :
                (i % 5 == 3) ? EnemyRole.Rear :
                               EnemyRole.Blocker;

            ai.SetRole(role); // will be added to EnemyAI in the next step
        }
    }
}
