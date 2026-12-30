using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using static FishItem;

public class FishingController : MonoBehaviour
{
    [SerializeField] Fisherman fisherman;
    [SerializeField] ReelWheel reelWheel;

    public Transform poleTip;
    public GameObject fishingLine;
    public GameObject bobber;

    public float castForce = 10f;

    private GameObject activeBobber;
    private GameObject activeLine;

    private float checkInterval = 2f;

    private FishItem currentFishItem;

    private CaughtFish currentFish;

    private float passingPercent = 0.7f; // 70% passing notes required to catch the fish
    private float missPenaltySeverity = 0.55f;

    [SerializeField] MusicController musicController;
    [SerializeField] Inventory playerInventory;
    [SerializeField] FishingReward fishingReward;
    [SerializeField] PlayerStats playerStats;
    [SerializeField] PlayerEquipment playerEquipment;
    [SerializeField] RarityConfig rarityConfig;
    [SerializeField] BonusReel bonusReel;
    [Header("Catch/Fail Feedback")]
    [SerializeField] private GameObject catchPopupPrefab;
    [SerializeField] private GameObject failPopupPrefab;
    [SerializeField] private RectTransform canvasTransform;
    [SerializeField] private ControlToggler controlToggler;
    [SerializeField] private NoteHitManager noteHitManager;

    private MovementController playerMovement;
    private FishingState currentState = FishingState.Idle;

    public FishingState CurrentState
    {
        get => currentState;
        private set
        {
            currentState = value;

            // The player stands still for the whole encounter, from the hook until the reel ends.
            playerMovement.MovementLocked = value == FishingState.Hooked || value == FishingState.Reeling;
        }
    }

    // Fired when a fishing encounter ends, either way. bool = was the fish caught.
    public event Action<bool> OnFishingEncounterEnded;
    public event Action<CaughtFish> OnFishCaught;

    private void Awake()
    {
        playerMovement = fisherman.GetComponent<MovementController>();
    }

    private void Update()
    {
        UpdateLine();
    }

    private void OnEnable()
    {
        WaterController.OnBobberEnteredWater += HandleBobberEntered;
        reelWheel.OnReelComplete += HandleReelComplete;

    }

    private void OnDisable()
    {
        WaterController.OnBobberEnteredWater -= HandleBobberEntered;
        reelWheel.OnReelComplete -= HandleReelComplete;
    }

    public void Cast()
    {
        if (CurrentState == FishingState.Idle)
        {
            StartCast();
        }
        else if (CurrentState == FishingState.WaitingForBite)
        {
            CancelCast();
        }
        // Hooked / Reeling: casting input is ignored entirely - Fisherman shouldn't even call
        // Cast() in these states, but this guards against it regardless.
    }

    private void StartCast()
    {
        activeBobber = Instantiate(bobber, poleTip.position, poleTip.rotation);
        activeLine = Instantiate(fishingLine, poleTip.position, poleTip.rotation);

        Rigidbody rb = activeBobber.GetComponent<Rigidbody>();
        rb.linearVelocity = poleTip.forward * castForce;

        CurrentState = FishingState.WaitingForBite;
    }

    private void UpdateLine()
    {
        if (activeBobber == null || activeLine == null)
            return;

        Vector3 start = poleTip.position;
        Vector3 end = activeBobber.transform.position;

        activeLine.transform.position = (start + end) * 0.5f;
        activeLine.transform.LookAt(end);

        float dist = Vector3.Distance(start, end);
        Vector3 scale = activeLine.transform.localScale;
        scale.z = dist * 0.5f;
        activeLine.transform.localScale = scale;
    }

    private void HandleBobberEntered(GameObject bobberObj)
    {
        if (bobberObj != activeBobber)
            return;

        if (CurrentState != FishingState.WaitingForBite)
            return;

        Debug.Log("FishingController: Bobber entered water");
        StartCoroutine(BiteCheckCoroutine());
    }

    private IEnumerator BiteCheckCoroutine()
    {
        Debug.Log("Started fishing!");

        while (CurrentState == FishingState.WaitingForBite)
        {
            yield return new WaitForSeconds(checkInterval);

            if (CurrentState != FishingState.WaitingForBite)
                yield break; // player cancelled while we were waiting

            int roll = UnityEngine.Random.Range(1, 10 - playerStats.Luck);
            Debug.Log($"Rolled a {roll} (1 in {10 - playerStats.Luck} chance)");

            if (roll == 1)
            {
                TutorialManager.Instance.ShowIfUnseen("Hooked", "Looks like you hooked your first fish! Prepare to reel it in.");
                HandleHookedAction();
                yield break;
            }
        }
    }

    private void HandleHookedAction()
    {
        Debug.Log("Fish hooked!");
        CurrentState = FishingState.Hooked;

        if (!playerEquipment.ConsumeBait(out _))
        {
            Debug.Log("No bait equipped.");
        }

        FishSelectionContext context = new FishSelectionContext();
        foreach (var effect in playerEquipment.GetActiveEffects())
        {
            effect.OnBeforeFishSelected(context);
        }

        FishItem.Rarity rarity = DetermineRarity(context);

        if (fishingReward.GetRandomFishWithRarity(rarity) is FishItem species)
        {
            currentFishItem = species;
            currentFish = CaughtFishBuilder.BuildFish(species, rarity, context);
            DetermineDifficulty(species, currentFish);
        }

        fisherman.StartReeling();
        CurrentState = FishingState.Reeling;
        reelWheel.StartReelWheel();
    }


    private void HandleReelComplete(bool caught)
    {
        Debug.Log(caught ? "Player caught the fish!" : "Player failed to catch the fish.");

        fisherman.Reel();

        if (caught)
        {
            ReeledIn();
        }
        else
        {
            CleanUpTackle();
            SpawnFailPopup();
        }

        currentFishItem = null;
        CurrentState = FishingState.Idle;

        OnFishingEncounterEnded?.Invoke(caught);
        bonusReel.Reset();
    }

    private void CancelCast()
    {
        Debug.Log("Reeling In (cancelled - no bite yet)!");
        CleanUpTackle();
        CurrentState = FishingState.Idle;
    }

    private void CleanUpTackle()
    {
        if (activeBobber != null)
            Destroy(activeBobber);

        if (activeLine != null)
            Destroy(activeLine);

        activeBobber = null;
        activeLine = null;
    }

    private void DetermineDifficulty(FishItem fishItem, CaughtFish fish)
    {
        float fishDifficulty = FishingMath.CalculateFishDifficultyProduct(
            fishItem.BaseDifficulty,
            fishItem.GetRarityMultiplier(fish.rarity),
            fishItem.CustomDifficultyMultiplier,
            fish.fishSize
        );

        float relativeDifficulty = fishDifficulty / playerStats.CatchStrength;

        TimingDifficulty tier;
        if (relativeDifficulty >= 1.75f)
            tier = TimingDifficulty.Hard;
        else if (relativeDifficulty > 1.0f)
            tier = TimingDifficulty.Medium;
        else
            tier = TimingDifficulty.Easy;

        musicController.SetDifficulty(tier);

        Debug.Log($"Fish difficulty: {fishDifficulty}, relative: {relativeDifficulty}, tier chosen: {tier}");
    }

    private FishItem.Rarity DetermineRarity(FishSelectionContext context)
    {
        Debug.Log("Determine Rarity was called");

        if (context.forcedRarity.HasValue)
        {
            Debug.Log($"Rarity forced to {context.forcedRarity.Value} by equipped effect.");
            return context.forcedRarity.Value;
        }

        float strength = playerStats.RarityStrength;

        List<(FishItem.Rarity rarity, float weight)> weightedPool = new();
        float totalWeight = 0f;

        foreach (var config in rarityConfig.rarityWeights)
        {
            float weight = rarityConfig.GetWeight(config, strength);
            if (weight <= 0f) continue;

            weightedPool.Add((config.rarity, weight));
            totalWeight += weight;
        }

        float roll = UnityEngine.Random.Range(0f, totalWeight);
        float cumulative = 0f;

        foreach (var (rarity, weight) in weightedPool)
        {
            cumulative += weight;
            if (roll <= cumulative)
            {
                Debug.Log("The rarity roll determine that the fish is " + rarity.ToString());
                return rarity;
            }
        }

        Debug.Log("Fish was common cause something went wrong");
        return FishItem.Rarity.Common;
    }

    private void ReeledIn()
    {
        //What to do:
        // Pause player controls 
        // Throw the fish into the player's hand
        // Add the fish to the player's inventory
        // Pull up the catch popup with the fish's information
        // Wait for the player to make an action to close the popup, or automatically close it after a few seconds
        Debug.Log("Fish reeled in!");

        CleanUpTackle();
        musicController.StopMusic();
        currentFish.sellPrice += fishingReward.AwardBonusCurrency(currentFish.species.BaseValue, bonusReel.GetBonusHits(), musicController.GetNoteCount());

        //pause player movement

        //controlToggler.FreezeControls();

        // Throw the fish into the player's hand

        // Add the fish to the player's inventory

        Debug.Log($"Adding {currentFish.species.ItemName}, of rarity {currentFish.rarity}, and of size {currentFish.fishSize} : {currentFish.size} to inventory.");
        playerInventory.AddCaughtFish(currentFish);

        // Pull up the catch popup with the fish's information

        SpawnCatchPopup(currentFish);

        // Wait for the player to make an action to close the popup, or automatically close it after a few seconds



        OnFishCaught?.Invoke(currentFish);
        TutorialManager.Instance.ShowIfUnseen("First_Catch", "You caught your first fish! Check it out by pressing [E] to open your backpack.");

    }


    public float GetProgress()
    {
        return FishingMath.CalculateHitProgress(

            playerStats.CatchStrength,

            FishingMath.CalculateFishDifficultyProduct(
                currentFishItem.BaseDifficulty, 
                currentFish.species.GetRarityMultiplier(currentFish.rarity), 
                currentFishItem.CustomDifficultyMultiplier, 
                currentFish.fishSize
             ),

            FishingMath.CalculateNotesNeededAtParity(passingPercent, musicController.GetNoteCount())

        );
    }

    public float GetMissPenalty()
    {
        return FishingMath.CalculateMissPenalty(currentFishItem.BaseDifficulty, FishingMath.CalculateNotesNeededAtParity(passingPercent, musicController.GetNoteCount()), missPenaltySeverity);
    }

    private void SpawnCatchPopup(CaughtFish fish)
    {
        if (catchPopupPrefab == null || canvasTransform == null) return;

        int totalHits = noteHitManager.GetTotalHits();
        float hitRatio = totalHits / (float)musicController.GetNoteCount();


        GameObject popup = Instantiate(catchPopupPrefab, canvasTransform);
        CatchResultPopup popupScript = popup.GetComponent<CatchResultPopup>();
        if (popupScript != null)
        {
            popupScript.Show(fish, hitRatio);
        }
    }

    private void SpawnFailPopup()
    {
        if (failPopupPrefab == null || canvasTransform == null) return;

        GameObject popup = Instantiate(failPopupPrefab, canvasTransform);
        CatchResultPopup popupScript = popup.GetComponent<CatchResultPopup>();
        if (popupScript != null)
        {
            popupScript.Show(null);
        }
            // FailResultPopup (or however you build it) can self-manage its own display/dismiss timing,
            // same self-contained pattern as HitFeedbackPopup - no data needed, just instantiate and let it run.
        }
    }