using UnityEngine;
using UnityEngine.SceneManagement;

public class GameManager : MonoBehaviour
{
    public static GameManager Instance;

    [Header("Run Settings")]
    public int totalLevels;            // loaded from PlayerPrefs on first boot (default 5)
    public int currentLevel = 1;       // starts at 1; increments when you take the exit

    [Header("Difficulty")]
    [Tooltip("x = level index (1..N), y = multiplier. If null/empty, a linear fallback is used.")]
    public AnimationCurve difficultyCurve =
        new AnimationCurve(
            new Keyframe(1f, 1f),      // L1 = 1.0x
            new Keyframe(3f, 1.6f),    // L3 ≈ 1.6x
            new Keyframe(5f, 2.2f),    // L5 ≈ 2.2x
            new Keyframe(10f, 3.0f)    // L10 = 3.0x
        );

    [Header("Signals")]
    public static System.Action<int, float> OnLevelStarted; // (levelIndex, difficulty)
    public static System.Action<int> OnLevelEnded;          // (levelIndex) fired before increment

    public float Difficulty
    {
        get
        {
            if (difficultyCurve == null || difficultyCurve.length == 0)
            {
                // Fallback: gentle linear ramp (1.0 at L1 → 1.0 + 0.25*(L-1))
                return 1f + 0.25f * Mathf.Max(0, currentLevel - 1);
            }
            return Mathf.Max(1f, difficultyCurve.Evaluate(currentLevel));
        }
    }

    void Awake()
    {
        if (Instance == null)
        {
            Instance = this;
            DontDestroyOnLoad(gameObject);

            // Pull run length (defaults to 5 if not set by your Unity main menu flow)
            totalLevels = PlayerPrefs.GetInt("TotalLevels", 5);
            SceneManager.sceneLoaded += HandleSceneLoaded;
        }
        else
        {
            Destroy(gameObject);
        }
    }

    // Re-broadcast per-level start after a scene load so enemies can reset their per-level state
    private void HandleSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        OnLevelStarted?.Invoke(currentLevel, Difficulty);
    }

    public void GoToNextLevel()
    {
        if (currentLevel < totalLevels)
        {
            OnLevelEnded?.Invoke(currentLevel);

            currentLevel++;
            Debug.Log($"Proceeding to Level {currentLevel} (difficulty x{Difficulty:0.00})");

            // Reload same scene index to regenerate dungeon content
            SceneManager.LoadScene(SceneManager.GetActiveScene().buildIndex);
        }
        else
        {
            WinGame();
        }
    }

    private void WinGame()
    {
        Debug.Log("You have cleared all the levels! YOU WIN!");
        SceneManager.sceneLoaded -= HandleSceneLoaded;
        SceneManager.LoadScene("MainMenu");
    }
}
