using BaboonAPI.Hooks.Tracks;
using BepInEx;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using TMPro;
using TootTallyAccounts;
using TootTallyCore.APIServices;
using TootTallyCore.Graphics;
using TootTallyCore.Graphics.Animations;
using TootTallyCore.Utils.Assets;
using TootTallyCore.Utils.Helpers;
using TootTallyCore.Utils.TootTallyGlobals;
using TootTallyCore.Utils.TootTallyNotifs;
using TootTallyGameModifiers;
using TootTallyLeaderboard.Compatibility;
using TrombLoader.CustomTracks;
using TrombLoader.Data;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.Localization.Components;
using UnityEngine.UI;
using UnityEngine.Video;
using static TootTallyCore.APIServices.SerializableClass;

namespace TootTallyLeaderboard.Replays
{
    public static class ReplaySystemManager
    {
        public static List<string> incompatibleReplayPluginBuildDate = new List<string> { "20230106" };

        private const float SWIRLY_SPEED = 0.5f;

        private static int _targetFramerate;
        public static bool wasPlayingReplay => TootTallyGlobalVariables.wasReplaying;
        private static bool _hasPaused, _hasRewindReplay;
        private static bool _hasReleaseToot, _lastIsTooting;

        private static float _elapsedTime;
        public static float gameSpeedMultiplier => TootTallyGlobalVariables.gameSpeedMultiplier;

        private static string _replayUUID;
        private static string _replayFileName;
        private static float _replayTracktime;

        private static NewReplaySystem _replay;
        private static GameObject _toottallyPauseWarning;
        private static ReplayManagerState _replayManagerState;
        private static Slider _replaySpeedSlider, _replayTimestampSlider;
        private static VideoPlayer _videoPlayer;
        private static TMP_Text _replayIndicatorMarquee;
        private static readonly Vector3 _marqueeScroll = new Vector3(60, 0, 0);
        private static readonly Vector3 _marqueeStartingPosition = new Vector3(500, -100, 100);
        private static GameController _currentGCInstance;
        private static SecondDegreeDynamicsAnimation _pausePointerAnimation;
        private static GameObject _pauseArrow;
        private static Vector2 _pauseArrowDestination;

        private static GameObject _bgGameObject;
        private static TromboneEventManager[] _eventManagers;
        private static bool _currentInputState = false;

        private static GameObject _tootTallyScorePanel;
        private static LoadingIcon _loadingSwirly;
        private static LevelSelectController _currentLevelSelectInstance;
        #region GameControllerPatches

        [HarmonyPatch(typeof(GameController), nameof(GameController.Start))]
        [HarmonyPrefix]
        public static void GameControllerPrefixPatch(GameController __instance)
        {
            TootTallyGlobalVariables.wasReplaying = _replayFileName != null && _replayFileName != "Spectating";
            _tootTallyScorePanel = null;
            if (_replay == null)
            {
                _replayManagerState = ReplayManagerState.None;
                _replay = new NewReplaySystem();
            }
        }

        [HarmonyPatch(typeof(GameController), nameof(GameController.Start))]
        [HarmonyPostfix]
        public static void GameControllerPostfixPatch(GameController __instance)
        {
            _currentGCInstance = __instance;
            if (__instance.freeplay) return;

            if (_replayFileName == null && !TootTallyGlobalVariables.isSpectating)
                OnRecordingStart();
            else if (TootTallyGlobalVariables.isSpectating)
            {
                _replayFileName = "Spectating";
                _replayManagerState = ReplayManagerState.Spectating;
            }
            else
            {
                OnReplayingStart();
                if (!Plugin.Instance.option.ShowcaseMode.Value)
                    SetReplayUI(__instance);
            }

            _pausePointerAnimation = new SecondDegreeDynamicsAnimation(2.5f, 1f, 0.85f);

            _bgGameObject = __instance.bgcontroller.fullbgobject;
            if (_bgGameObject)
                _replay._backgroundPuppetController = _bgGameObject.GetComponent<BackgroundPuppetController>();
            _eventManagers = _bgGameObject.GetComponentsInChildren<TromboneEventManager>();
        }

        [HarmonyPatch(typeof(GameController), nameof(GameController.buildNotes))]
        [HarmonyPrefix]
        public static void OnBuildNoteSaveNoteSpacing(GameController __instance)
        {
            switch (_replayManagerState)
            {
                case ReplayManagerState.Recording:
                    _replay.SetReplayDefaultNoteLength(__instance.defaultnotelength);
                    break;
                case ReplayManagerState.Replaying:
                    /*if (_replay.GetVersion.CompareTo("2.0.1") >= 0)
                        __instance.defaultnotelength = _replay.GetDefaultNoteLength();*/
                    break;
            }
        }

        [HarmonyPatch(typeof(GameController), nameof(GameController.playsong))]
        [HarmonyPostfix]
        public static void OnGameControllerPlaySongSetReplayStartTime()
        {
            if (TootTallyGlobalVariables.isSpectating) return;

            if (_replay != null && !wasPlayingReplay)
            {
                SetReplayUUID();
                _replay.SetStartTime();
            }
        }

        [HarmonyPatch(typeof(CurtainController), nameof(CurtainController.closeCurtain))]
        [HarmonyPostfix]
        public static void OnCurtainControllerCloseCurtainSetReplayEndTime()
        {
            if (!wasPlayingReplay)
                _replay?.SetEndTime();
        }

        //This is when the video player is created.
        [HarmonyPatch(typeof(BGController), nameof(BGController.setUpBGControllerRefsDelayed))]
        [HarmonyPostfix]
        public static void OnSetUpBGControllerRefsDelayedPostFix(BGController __instance)
        {
            try
            {
                GameObject bgObj = GameObject.Find("BGCameraObj").gameObject;
                _videoPlayer = bgObj.GetComponentInChildren<VideoPlayer>();
            }
            catch (Exception e)
            {
                Plugin.LogWarning(e.ToString());
                Plugin.LogWarning("Couldn't find VideoPlayer in background");
            }

            if (_replayManagerState == ReplayManagerState.Replaying)
            {
                if (_videoPlayer != null)
                {
                    _replaySpeedSlider.onValueChanged.AddListener((float value) =>
                    {
                        _videoPlayer.playbackSpeed = value;
                    });
                    _replayTimestampSlider.onValueChanged.AddListener((float value) =>
                    {
                        _videoPlayer.time = _videoPlayer.length * value;
                    });
                }
            }
        }

        [HarmonyPatch(typeof(GameController), nameof(GameController.isNoteButtonPressed))]
        [HarmonyPostfix]
        public static void GameControllerIsNoteButtonPressedPostfixPatch(GameController __instance, ref bool __result) // Take isNoteButtonPressed's return value and changed it to mine, hehe
        {
            switch (_replayManagerState)
            {
                case ReplayManagerState.Recording:
                    if (_hasReleaseToot && _lastIsTooting != __result)
                        _replay.RecordToot(__instance.musictrack.time, __instance.noteholderr.anchoredPosition.x, __result);
                    break;
                case ReplayManagerState.Replaying:
                    __result = _replay.GetIsTooting;
                    break;
            }

            if (!__result && !_hasReleaseToot) //If joseph is holding the key before the song start
                _hasReleaseToot = true;
            _lastIsTooting = __result;
        }

        [HarmonyPatch(typeof(PointSceneController), nameof(PointSceneController.Start))]
        [HarmonyPostfix]
        public static void PointSceneControllerPostfixPatch()
        {
            switch (_replayManagerState)
            {
                case ReplayManagerState.Recording:
                    OnRecordingStop();
                    _replayFileName = null;
                    break;
                case ReplayManagerState.Replaying:
                    GameModifierManager.LoadBackedupModifiers();
                    OnReplayingStop();
                    break;
            }
        }

        [HarmonyPatch(typeof(PointSceneController), nameof(PointSceneController.Start))]
        [HarmonyPostfix]
        public static void SetPointSceneControllerCustomUI(PointSceneController __instance)
        {
            __instance.txt_trackname.supportRichText = true;

            if (gameSpeedMultiplier != 1f)
            {
                Color color = Color.Lerp(new Color(.1f, .1f, .85f), Color.red, (gameSpeedMultiplier - .5f) / 1.5f);
                string colorStringHeader = $"<Color='#{ColorUtility.ToHtmlStringRGBA(color)}'>";
                string colorStringFoot = $"</Color>";
                __instance.txt_trackname.text += $" {colorStringHeader}({gameSpeedMultiplier:0.00}x){colorStringFoot}";

            }

            string modifiers = GameModifierManager.GetModifiersString();
            if (!string.IsNullOrEmpty(modifiers) && !modifiers.ToLower().Contains("none"))
                __instance.txt_trackname.text += $" [{modifiers}]";

            if (wasPlayingReplay)
            {
                __instance.prevhigh = GlobalVariables.gameplay_scoretotal; // prevents the new high score text from showing
                __instance.txt_prevhigh.text = _replay.GetUsername;
                GameObject prevHighLabel = GameObject.Find("Canvas/FullPanel/LeftLabels/PREV. HI SCORE");
                Text[] prevHighLabelText = prevHighLabel.GetComponentsInChildren<Text>();
                foreach (Text text in prevHighLabelText)
                    text.text = "Player"; // TODO: this should probably be localised at some point in the future
            }
            else
            {
                GameObject lowerRightPanel = __instance.yellowwave.transform.parent.gameObject;

                GameObject UICanvas = lowerRightPanel.transform.parent.gameObject;

                if (!TootTallyGlobalVariables.isPlayingMultiplayer)
                    GameObjectFactory.CreateCustomButton(UICanvas.transform, new Vector2(-225, -225), new Vector2(64, 20), "Replay", "WatchReplayButton", delegate
                    {
                        _replayFileName = "TempReplay";
                        _replay.SetUsernameAndSongName(TootTallyUser.userInfo.username, GlobalVariables.chosen_track_data.trackname_long);
                        Plugin.LogInfo("TempReplay Loaded");
                        __instance.clickRetry();
                    })
                    .textHolder.fontSize = 14;

                GameObject ttHitbox = LeaderboardFactory.CreateDefaultPanel(UICanvas.transform, new Vector2(365, -23), new Vector2(56, 112), "ScorePanelHitbox");
                GameObjectFactory.CreateSingleText(ttHitbox.transform, "ScorePanelHitboxText", "<", GameObjectFactory.TextFont.Multicolore);

                GameObject panelBody = LeaderboardFactory.CreateDefaultPanel(UICanvas.transform, new Vector2(750, 0), new Vector2(600, 780), "TootTallyScorePanel");
                _tootTallyScorePanel = panelBody.transform.Find("scoresbody").gameObject;
                VerticalLayoutGroup vertLayout = _tootTallyScorePanel.AddComponent<VerticalLayoutGroup>();
                vertLayout.padding = new RectOffset(2, 2, 2, 2);
                vertLayout.childAlignment = TextAnchor.MiddleCenter;
                vertLayout.childForceExpandHeight = vertLayout.childForceExpandWidth = true;
                _loadingSwirly = GameObjectFactory.CreateLoadingIcon(panelBody.transform, Vector2.zero, new Vector2(128, 128), AssetManager.GetSprite("icon.png"), true, "LoadingSwirly");
                _loadingSwirly.Show();
                _loadingSwirly.StartRecursiveAnimation();

                new SlideTooltip(ttHitbox, panelBody, new Vector2(750, 0), new Vector2(225, 0));
            }

        }

        [HarmonyPatch(typeof(PointSceneController), nameof(PointSceneController.doneWithCountUp))]
        [HarmonyPostfix]
        public static void OnDoneWIthCountUpUpdateFCLogo(PointSceneController __instance)
        {
            if (_replay.IsFullCombo && Plugin.Instance.option.ShowCoolS.Value)
                DisplayFCLogo(__instance);
        }

        //This is just in case they have InstantScore Plugin
        [HarmonyPatch(typeof(PointSceneController), nameof(PointSceneController.doCoins))]
        [HarmonyPostfix]
        public static void OnDoCoinsUpdateFCLogo(PointSceneController __instance)
        {
            if (_replay.IsFullCombo && Plugin.Instance.option.ShowCoolS.Value)
                DisplayFCLogo(__instance);
        }

        private static void DisplayFCLogo(PointSceneController __instance)
        {
            __instance.giantscoretext.text = "You suck";
            __instance.giantscoretext.fontSize = 20;
            __instance.giantscoretext.horizontalOverflow = HorizontalWrapMode.Overflow;
            __instance.giantscoretextshad.text = "You suck";
            __instance.giantscoretextshad.fontSize = 20;
            __instance.giantscoretextshad.horizontalOverflow = HorizontalWrapMode.Overflow;
            if (_replay.IsTripleS)
                __instance.giantscorediamond.transform.Find("cool-s").GetComponent<Image>().sprite = AssetManager.GetSprite("Cool-sss.png");
            __instance.giantscorediamond.transform.Find("cool-s").gameObject.SetActive(true);
        }

        [HarmonyPatch(typeof(PointSceneController), nameof(PointSceneController.doCoins))]
        [HarmonyPostfix]
        public static void ReplayIndicator(PointSceneController __instance)
        {
            if (!wasPlayingReplay) return; // Replay not running, an actual play happened
            __instance.tootstext.text = "Replay Done";
        }

        [HarmonyPatch(typeof(PointSceneController), nameof(PointSceneController.updateSave))]
        [HarmonyPrefix]
        public static bool AvoidSaveChange() => !wasPlayingReplay; // Don't touch the savefile if we just did a replay

        [HarmonyPatch(typeof(PointSceneController), nameof(PointSceneController.checkScoreCheevos))]
        [HarmonyPrefix]
        public static bool AvoidAchievementCheck() => !wasPlayingReplay; // Don't check for achievements if we just did a replay

        [HarmonyPatch(typeof(GameController), nameof(GameController.Update))]
        [HarmonyPrefix]
        public static void GameControllerUpdatePrefixPatch(GameController __instance)
        {
            switch (_replayManagerState)
            {
                case ReplayManagerState.Recording:
                    _elapsedTime += Time.deltaTime;
                    if (_elapsedTime >= 1f / _targetFramerate)
                    {
                        _elapsedTime = 0;
                        _replay.RecordFrameData(__instance, __instance.musictrack.time, __instance.noteholderr.anchoredPosition.x);
                    }
                    break;
                case ReplayManagerState.Replaying:
                    if (!_hasRewindReplay && !__instance.retrying && _replayTracktime != 0) //have to skip a frame when rewinding because dev is using LeanTween to move the play area... and it only updates on the second frame after rewinding :|
                    {
                        _replayTracktime += Time.deltaTime * gameSpeedMultiplier;
                        _replay.PlaybackReplay(__instance, _replayTracktime);
                    }
                    else if (_replayTracktime == 0)
                        SyncMusictrackTimeDuringReplay(__instance);

                    _hasRewindReplay = false;
                    break;
            }
        }

        [HarmonyPatch(typeof(GameController), nameof(GameController.syncTrackPositions))]
        [HarmonyPrefix]
        public static void SyncMusictrackTimeDuringReplay(GameController __instance)
        {
            if (wasPlayingReplay)
                _replayTracktime = __instance.musictrack.time;
        }

        [HarmonyPatch(typeof(GameController), nameof(GameController.doScoreText))]
        [HarmonyPostfix]
        public static void OnDoScoreSaveLastTally(object[] __args)
        {
            if (_replayManagerState == ReplayManagerState.Recording)
                _replay.SaveLastNoteTally((int)__args[0]);
        }

        [HarmonyPatch(typeof(GameController), nameof(GameController.Update))]
        [HarmonyPostfix]
        public static void GameControllerUpdatePostfixPatch(GameController __instance)
        {
            switch (_replayManagerState)
            {
                case ReplayManagerState.Replaying:
                    if (Plugin.Instance.option.ShowcaseMode.Value) break;
                    _replayTimestampSlider.SetValueWithoutNotify(__instance.musictrack.time / __instance.musictrack.clip.length);
                    if (_replayIndicatorMarquee.text.Equals(""))
                    {
                        _replayIndicatorMarquee.text = $"Watching {_replay.GetUsername} play {_replay.GetSongName}" + (gameSpeedMultiplier != 1f ? $" [{gameSpeedMultiplier:0.00}x]" : "");
                    }
                    _replayIndicatorMarquee.transform.localPosition -= _marqueeScroll * Time.deltaTime;
                    if (_replayIndicatorMarquee.transform.localPosition.x <= -1000)
                    {
                        _replayIndicatorMarquee.transform.localPosition = _marqueeStartingPosition;
                    }
                    break;
                case ReplayManagerState.Paused:
                    if (_pauseArrowDestination != null && _pauseArrow != null)
                        _pauseArrow.GetComponent<RectTransform>().anchoredPosition = _pausePointerAnimation.GetNewVector(_pauseArrowDestination, Time.deltaTime);
                    break;
            }
        }

        [HarmonyPatch(typeof(GameController), nameof(GameController.getScoreAverage))]
        [HarmonyPrefix]
        public static void GameControllerGetScoreAveragePrefixPatch(GameController __instance)
        {
            switch (_replayManagerState)
            {
                case ReplayManagerState.Recording:
                    _replay.RecordNoteDataPrefix(__instance);
                    break;
                case ReplayManagerState.Replaying:
                    _replay.SetNoteScorePrefix(__instance);
                    break;
            }
        }


        [HarmonyPatch(typeof(GameController), nameof(GameController.getScoreAverage))]
        [HarmonyPostfix]
        public static void GameControllerGetScoreAveragePostfixPatch(GameController __instance)
        {
            switch (_replayManagerState)
            {
                case ReplayManagerState.Recording:
                    _replay.RecordNoteDataPostfix(__instance);
                    break;
                case ReplayManagerState.Replaying:
                    _replay.SetNoteScorePostFix(__instance);
                    break;
            }

        }
        [HarmonyPatch(typeof(PauseCanvasController), nameof(PauseCanvasController.Awake))]
        [HarmonyPostfix]
        static void PauseCanvasAddWarning(PauseCanvasController __instance)
        {
            _toottallyPauseWarning = GameObject.Instantiate(__instance.control_hint_box, __instance.panelobj.transform.parent);
            _toottallyPauseWarning.transform.localScale = new Vector3(0, 0, 1);
            var rect = _toottallyPauseWarning.GetComponent<RectTransform>();
            rect.anchoredPosition = Vector2.zero;
            rect.sizeDelta = new Vector2(210, 46);
            rect.anchorMin = rect.anchorMax = new Vector2(.5f, .18f);
            rect.pivot = new Vector2(.5f, .5f);
            _toottallyPauseWarning.GetComponent<Image>().color = new Color(.1f, .1f, 0, .5f);
            var border = _toottallyPauseWarning.transform.Find("border").gameObject;
            border.GetComponent<Image>().color = new Color(1, 1, 0, .3f);
            var content = _toottallyPauseWarning.transform.Find("content").gameObject;
            GameObjectFactory.DestroyFromParent(content, "img-btn_r");
            GameObjectFactory.DestroyFromParent(content, "img-btn_minus");
            GameObjectFactory.DestroyFromParent(content, "img-btn_plus");
            GameObjectFactory.DestroyFromParent(content, "txt-track-vol");

            var text = content.transform.Find("txt-quick-restart").GetComponent<Text>();
            if (text.TryGetComponent(out LocalizeStringEvent locEvent))
                GameObject.DestroyImmediate(locEvent);
            text.text = "Scores will not submit if you pause";
            text.fontSize = 8;
            text.rectTransform.anchoredPosition = Vector2.zero;
            text.rectTransform.anchorMin = text.rectTransform.anchorMax = text.rectTransform.pivot = new Vector2(.5f, .5f);
            text.rectTransform.sizeDelta = new Vector2(180, 0);
            text.alignment = TextAnchor.MiddleCenter;
        }


        [HarmonyPatch(typeof(PauseCanvasController), nameof(PauseCanvasController.showPausePanel))]
        [HarmonyPostfix]
        static void PauseCanvasControllerShowPausePanelPostfixPatch(PauseCanvasController __instance)
        {
            switch (_replayManagerState)
            {
                case ReplayManagerState.Recording:
                    if (_replayUUID != null && _replayUUID != "")
                        Plugin.Instance.StartCoroutine(TootTallyAPIService.OnReplayStopUUID(TootTallyAccounts.Plugin.GetAPIKey, _replayUUID));
                    Plugin.LogInfo($"UUID deleted: {_replayUUID}");
                    _replayUUID = null;
                    if (_replayFileName == null)
                        OnPauseAddReplayButton(__instance);
                    break;
                case ReplayManagerState.Replaying:
                    _replaySpeedSlider.value = 1f;
                    //_replaySpeedSlider.onValueChanged.RemoveAllListeners();
                    //Time.timeScale = 1f;
                    OnPauseChangeButtonText(__instance);
                    break;
            }

            _pauseArrow = __instance.pausearrow;
            _hasPaused = true;
            _replayManagerState = ReplayManagerState.Paused;
        }

        [HarmonyPatch(typeof(GameController), nameof(GameController.pauseQuitLevel))]
        [HarmonyPostfix]
        static void GameControllerPauseQuitLevelPostfixPatch(GameController __instance)
        {
            HidePauseWarning();
            if (wasPlayingReplay)
                GameModifierManager.LoadBackedupModifiers();
            _replay.ClearData();
            _replayManagerState = ReplayManagerState.None;
            _replayFileName = null;
        }

        [HarmonyPatch(typeof(GameController), nameof(GameController.resumeTrack))]
        [HarmonyPostfix]
        public static void GameControllerResumeTrackPostfixPatch(GameController __instance)
        {
            HidePauseWarning();
            if (_replayFileName != null && _replayFileName != "Spectating")
                _replayManagerState = ReplayManagerState.Replaying;
        }

        [HarmonyPatch(typeof(GameController), nameof(GameController.pauseRetryLevel))]
        [HarmonyPostfix]
        static void GameControllerPauseRetryLevelPostfixPatch(GameController __instance)
        {
            HidePauseWarning();
            if (_replayFileName == null)
                _replay.ClearData();
        }

        [HarmonyPatch(typeof(LevelSelectController), nameof(LevelSelectController.Start))]
        [HarmonyPostfix]
        public static void OnLevelselectControllerStartInstantiateReplay(LevelSelectController __instance)
        {
            _currentLevelSelectInstance = __instance;
            _replayFileName = null;
        }

        [HarmonyPatch(typeof(TromboneEventManager), nameof(TromboneEventManager.Update))]
        [HarmonyPostfix]
        public static void TromboneEventManagerPostfix(TromboneEventManager __instance)
        {
            if (_replayManagerState == ReplayManagerState.Replaying || _replayManagerState == ReplayManagerState.Paused)
            {
                Traverse.Create(__instance).Field("mousePosition").SetValue(_replay._mousePos);
                __instance.MousePositionUpdated.Invoke(new Vector3(_replay._mousePos.x / (float)_replay.ScreenWidth, _replay._mousePos.y / (float)_replay.ScreenHeight, 0f));
            }
        }

        [HarmonyPatch(typeof(TromboneEventInvoker), nameof(TromboneEventInvoker.LateUpdate))]
        [HarmonyPostfix]
        public static void TromboneEventInvokerPostfix(TromboneEventInvoker __instance)
        {
            if (_replay._isTooting)
            {
                if (_currentInputState == false)
                {
                    _currentInputState = true;
                    foreach (var manager in _eventManagers) manager.PlayerTootInputStart?.Invoke();
                }
            }
            else
            {
                if (_currentInputState == true)
                {
                    _currentInputState = false;
                    foreach (var manager in _eventManagers) manager.PlayerTootInputEnd?.Invoke();
                }
            }
        }

        #endregion

        public static NewReplaySystem.ReplayState ResolveLoadReplay(string replayId, LevelSelectController levelSelectControllerInstance)
        {
            _replay ??= new NewReplaySystem();
            _replay.ClearData();
            NewReplaySystem.ReplayState replayState = _replay.LoadReplay(replayId);
            switch (replayState)
            {
                case NewReplaySystem.ReplayState.ReplayLoadSuccess:
                    _replayFileName = replayId;
                    TootTallyGlobalVariables.gameSpeedMultiplier = _replay.GetReplaySpeed;
                    levelSelectControllerInstance.playbtn.onClick?.Invoke();
                    break;

                case NewReplaySystem.ReplayState.ReplayLoadNotFound:
                    TootTallyNotifManager.DisplayNotif("Downloading replay...");
                    Plugin.Instance.StartCoroutine(TootTallyAPIService.DownloadReplay(replayId, uuid =>
                    {
                        CachedReplays.AddReplayIfNotExist($"{Path.Combine(Paths.BepInExRootPath, "Replays/")}{replayId}.ttr", SongDataHelper.GetChoosenSongHash(levelSelectControllerInstance.alltrackslist[levelSelectControllerInstance.songindex].trackref));
                        ResolveLoadReplay(uuid, levelSelectControllerInstance);
                    }));
                    break;
                
                case NewReplaySystem.ReplayState.ReplayLoadErrorIncompatible:
                    break;
                case NewReplaySystem.ReplayState.ReplayLoadError:
                    break;

            }
            return replayState;
        }


        public static void SetReplayUUID()
        {
            var trackRef = GlobalVariables.chosen_track;
            var track = TrackLookup.lookup(trackRef);

            StartAPICallCoroutine(track);
        }

        public static void StartAPICallCoroutine(TromboneTrack track)
        {
            var songHash = SongDataHelper.GetSongHash(track);
            var songFilePath = SongDataHelper.GetSongFilePath(track);
            var isCustom = track is CustomTrack;

            Plugin.LogInfo($"Requesting UUID for {songHash}");
            Plugin.Instance.StartCoroutine(TootTallyAPIService.GetHashInDB(songHash, isCustom, songHashInDB =>
            {
                if (songHashInDB == 0)
                    _replayUUID = null;
                else if (!_hasPaused)
                    Plugin.Instance.StartCoroutine(TootTallyAPIService.GetReplayUUID(TootTallyAccounts.Plugin.GetAPIKey, songHash, ReplaySystemManager.gameSpeedMultiplier, UUID => _replayUUID = UUID));
            }));
        }

        public static void OnRecordingStart()
        {
            TootTallyGlobalVariables.wasReplaying = _hasPaused = _hasReleaseToot = false;
            _elapsedTime = 0;
            _targetFramerate = Application.targetFrameRate > 120 || Application.targetFrameRate < 1 ? 120 : Application.targetFrameRate; //Could let the user choose replay framerate... but risky for when they will upload to our server
            _replay.SetupRecording(_targetFramerate);
            _replayManagerState = ReplayManagerState.Recording;
            TootTallyGlobalVariables.isReplaying = false;
        }

        public static void OnReplayingStart()
        {
            _replayTracktime = 0;
            _replay.OnReplayPlayerStart();
            _lastIsTooting = _hasRewindReplay = false;
            _replayManagerState = ReplayManagerState.Replaying;
            TootTallyGlobalVariables.isReplaying = true;
            Plugin.LogInfo("Replay Started");
        }

        public static void OnRecordingStop()
        {
            _replayManagerState = ReplayManagerState.None;

            if (IsReplayValid())
            {
                SaveReplayToFile();
                if (ShouldSubmitReplay())
                    SendReplayFileToServer();
            }
        }

        public static bool IsReplayValid()
        {
            if (((AutoTootCompatibility.enabled && AutoTootCompatibility.WasAutoUsed) || TootTallyGlobalVariables.usedAutotoot) && !Plugin.Instance.option.SaveAutoTootedReplays.Value)
            {
                Plugin.LogInfo("AutoToot used, not saving replay.");
                return false; // Don't save anything if AutoToot was used.
            }
            if (_hasPaused)
            {
                Plugin.LogInfo("Paused during gameplay, not saving replay.");
                return false; //Don't save if paused during the play
            }

            if (_replayUUID == null)
            {
                Plugin.LogInfo("Replay UUID was null, not saving replay.");
                return false;
            }
            if (TootTallyGlobalVariables.isSpectating)
            {
                Plugin.LogInfo("Spectating someone, not saving replay.");
                return false;
            }

            if (TootTallyGlobalVariables.isPracticing)
            {
                Plugin.LogInfo("Practice mode enabled, not saving replay.");
                return false;
            }

            if (TootTallyGlobalVariables.isTournamentHosting)
            {
                Plugin.LogInfo("Tournament mode enabled, not saving replay.");
                return false;
            }
            return true;
        }

        public static bool ShouldSubmitReplay()
        {
            if (!Plugin.Instance.option.SubmitScores.Value)
            {
                TootTallyNotifManager.DisplayWarning("Submit scores turned off, skipping replay submission.");
                Plugin.LogInfo("Submit scores turned off, skipping replay submission.");
                return false;
            }
            if ((AutoTootCompatibility.enabled && AutoTootCompatibility.WasAutoUsed) || TootTallyGlobalVariables.usedAutotoot)
            {
                Plugin.LogInfo("AutoToot used, skipping replay submission.");
                TootTallyNotifManager.DisplayWarning("AutoToot used, skipping replay submission.");
                return false; // Don't submit anything if AutoToot was used.
            }
            if (HoverTootCompatibility.enabled && HoverTootCompatibility.DidToggleThisSong)
            {
                Plugin.LogInfo("HoverToot used, skipping replay submission.");
                TootTallyNotifManager.DisplayWarning("HoverToot used, skipping replay submission.");
                return false; // Don't submit anything if HoverToot was used.
            }
            if (CircularBreathingCompatibility.enabled && CircularBreathingCompatibility.IsActivated)
            {
                Plugin.LogInfo("CircularBreathing used, skipping replay submission.");
                TootTallyNotifManager.DisplayNotif("Circular Breathing enabled, Score submission disabled.");
                return false; // Don't submit anything if Circular Breathing is enabled
            }
            if (_hasPaused)
            {
                Plugin.LogInfo("Paused during gameplay, skipping replay submission.");
                TootTallyNotifManager.DisplayNotif("Pausing not allowed, Score submission disabled.");
                return false; //Don't submit if paused during the play
            }

            if (_replayUUID == null)
            {
                Plugin.LogInfo("Replay UUID was null, skipping replay submission.");
                TootTallyNotifManager.DisplayNotif("Replay UUID was null, skipping replay submission.");
                return false;
            }

            if (!GameModifierManager.GetShouldSubmitScore)
            {
                Plugin.LogInfo("Unrated modifier was used, skipping replay submission.");
                TootTallyNotifManager.DisplayNotif("Unrated modifier was used, skipping replay submission.");
                return false;
            }

            if (TootTallyGlobalVariables.isSpectating)
            {
                Plugin.LogInfo("Spectating someone, skipping replay submission.");
                return false;
            }

            if (TootTallyGlobalVariables.isPracticing)
            {
                Plugin.LogInfo("Practice mode enabled, skipping replay submission.");
                return false;
            }

            if (TootTallyGlobalVariables.isTournamentHosting)
            {
                Plugin.LogInfo("Tournament mode enabled, skipping replay submission.");
                return false;
            }

            if (!TootTallyGlobalVariables.allowSubmit)
            {
                TootTallyNotifManager.DisplayWarning("TTCore preventing score submit, skipping replay submission.");
                Plugin.LogInfo("TTCore preventing score submit, allowSubmit is false, skipping replay submission.");
                return false;
            }

            if (TootTallyUser.userInfo.username == "Guest")
            {
                TootTallyNotifManager.DisplayWarning("Not logged in, skipping replay submission.");
                Plugin.LogInfo("Not logged in, skipping replay submission.");
                return false;
            }

            if (!TootTallyUser.userInfo.allowSubmit)
            {
                TootTallyNotifManager.DisplayWarning("Unexpected error occured while submitting, skipping replay submission.");
                Plugin.LogInfo("Unexpected error occured while submitting, allowSubmit is false, skipping replay submission.");
                return false;
            }

            return true;
        }

        private static void SaveReplayToFile()
        {
            string replayDir = Path.Combine(Paths.BepInExRootPath, "Replays");
            Plugin.LogDebug("Replay directory: " + replayDir);

            // Create Replays directory in case it doesn't exist
            if (!Directory.Exists(replayDir))
            {
                Plugin.LogInfo("Replay directory not found. Creating new Replay folder directory.");
                Directory.CreateDirectory(replayDir);
            }

            if (_replayUUID == null)
                _replayUUID = _replay.GetSongName + string.Concat(Enumerable.Range(0, 32).Select(_ =>  UnityEngine.Random.Range(0, 10)));

            try
            {
                // FileHelper.WriteJsonToFile(replayDir + "\\", _replayUUID + ".ttr", _replay.GetRecordedReplayJson(_replayUUID));
                FileHelper.WriteBytesToFile(replayDir + "\\", _replayUUID + ".ttr", _replay.GetRecordedReplay(_replayUUID));
                CachedReplays.AddReplayIfNotExist($"{replayDir}\\{_replayUUID}.ttr", SongDataHelper.GetChoosenSongHash(GlobalVariables.chosen_track));
            }
            catch (Exception e)
            {
                Plugin.LogError(e.Message);
            }
        }

        private static void SetReplayUI(GameController __instance)
        {
            GameObject GameplayCanvas = GameObject.Find("GameplayCanvas").gameObject;
            GameObject UIHolder = GameplayCanvas.transform.Find("UIHolder").gameObject;
            SetReplaySpeedSlider(UIHolder.transform, __instance);
            SetReplayTimestampSlider(UIHolder.transform, __instance);
            SetReplayMarquees(UIHolder.transform);
            __instance.pointer.transform.localPosition -= new Vector3(2, 0, 0); //Small fix for cursor position
        }


        private static void SetReplaySpeedSlider(Transform canvasTransform, GameController __instance)
        {
            _replaySpeedSlider = GameObjectFactory.CreateSliderFromPrefab(canvasTransform, "SpeedSlider");
            _replaySpeedSlider.gameObject.AddComponent<GraphicRaycaster>();
            _replaySpeedSlider.transform.SetSiblingIndex(0);
            _replaySpeedSlider.value = 1;
            GameObject sliderHandle = _replaySpeedSlider.transform.Find("Handle Slide Area/Handle").gameObject;

            //Text above the slider
            TMP_Text floatingSpeedText = GameObjectFactory.CreateSingleText(_replaySpeedSlider.transform, "SpeedSliderFloatingText", "SPEED");
            floatingSpeedText.fontSize = 14;
            floatingSpeedText.alignment = TextAlignmentOptions.Center;
            floatingSpeedText.GetComponent<RectTransform>().anchoredPosition = new Vector2(-2, 30);

            //Text inside the slider
            #region Text Inside Slider
            TMP_Text replaySpeedSliderText = GameObjectFactory.CreateSingleText(sliderHandle.transform, "replaySliderText", "100");
            replaySpeedSliderText.GetComponent<RectTransform>().anchoredPosition = new Vector2(0, 5);
            replaySpeedSliderText.GetComponent<RectTransform>().sizeDelta = new Vector2(20, 21);
            replaySpeedSliderText.alignment = TextAlignmentOptions.Top;
            replaySpeedSliderText.fontSize = 8;
            replaySpeedSliderText.text = BetterScrollSpeedSliderPatcher.SliderValueToText(_replaySpeedSlider.value);
            _replaySpeedSlider.onValueChanged.AddListener((float value) =>
            {
                __instance.musictrack.pitch = _replaySpeedSlider.value * gameSpeedMultiplier;
                Time.timeScale = _replaySpeedSlider.value;
                replaySpeedSliderText.text = BetterScrollSpeedSliderPatcher.SliderValueToText(_replaySpeedSlider.value);
                __instance.musictrack.outputAudioMixerGroup = __instance.audmix_bgmus_pitchshifted;
                if (!TootTallyCore.Plugin.Instance.ChangePitch.Value)
                {
                    __instance.audmix.SetFloat("pitchShifterMult", 1f / (_replaySpeedSlider.value * gameSpeedMultiplier));
                }
                else
                {
                    __instance.audmix.SetFloat("pitchShifterMult", 1f / _replaySpeedSlider.value);
                }
                EventSystem.current.SetSelectedGameObject(null);
            });
            #endregion

            _replaySpeedSlider.gameObject.SetActive(Plugin.Instance.option.ShowReplaySpeedSlider.Value);
            _replaySpeedSlider.gameObject.GetComponent<RectTransform>().anchoredPosition = new Vector2(-150, 190);
        }

        //This is absolutely the worst and most scuffed thing in the world, the game hate it when you change the musictrack time
        private static float _lastReplayTimestamp;
        private static void SetReplayTimestampSlider(Transform canvasTransform, GameController __instance)
        {
            _replayTimestampSlider = GameObjectFactory.CreateSliderFromPrefab(canvasTransform, "TimestampSlider");
            _replayTimestampSlider.gameObject.AddComponent<GraphicRaycaster>();
            _replayTimestampSlider.transform.SetSiblingIndex(0);
            _replayTimestampSlider.value = _lastReplayTimestamp = 0f;

            _replayTimestampSlider.maxValue = 1f;
            _replayTimestampSlider.minValue = .01f;
            RectTransform rectTransform = _replayTimestampSlider.gameObject.GetComponent<RectTransform>();
            rectTransform.sizeDelta = new Vector2(800, 20);
            rectTransform.anchoredPosition = new Vector2(-0, -195);

            _replayTimestampSlider.onValueChanged.AddListener(value =>
            {
                if (Mathf.Abs(_lastReplayTimestamp - value) < .01f) return;
                _lastReplayTimestamp = value;
                for (int i = __instance.currentnoteindex; i <= __instance.beatstoshow && i < __instance.allnotes.Count - 1; i++)
                {
                    LeanTween.cancel(__instance.allnotes[i]);
                    __instance.allnotes[i].GetComponent<RectTransform>().localScale = Vector3.one;
                    __instance.allnotes[i].SetActive(i <= __instance.beatstoshow);
                }

                __instance.musictrack.time = __instance.musictrack.clip.length * value;
                TootTallyPatches.SetCurrentSongTime(__instance.musictrack.time);
                __instance.syncTrackPositions(__instance.musictrack.time); //SyncTrack in case smooth scrolling is on
                __instance.currentnoteindex = Mathf.Clamp(__instance.leveldata.FindIndex(note => note[0] * __instance.defaultnotelength >= Mathf.Abs((float)__instance.track_xpos_smoothscrolling)) - 1, 0, __instance.leveldata.Count - 1);
                __instance.grabNoteRefs(0); //the parameter is the note increment. Putting 0 just gets the noteData for currentnoteindex's value
                __instance.beatstoshow = __instance.currentnoteindex + TrombLoader.Plugin.Instance.beatsToShow.Value;
                _replay.OnReplayRewind(__instance.musictrack.time, __instance);

                for (int i = __instance.currentnoteindex; i <= __instance.beatstoshow && i < __instance.allnotes.Count - 1; i++)
                    __instance.allnotes[i].SetActive(true);

                _hasRewindReplay = true;
                EventSystem.current.SetSelectedGameObject(null);
            });
            _replayTimestampSlider.gameObject.SetActive(Plugin.Instance.option.ShowReplayTimestampSlider.Value);
        }

        private static void SetReplayMarquees(Transform canvasTransform)
        {
            _replayIndicatorMarquee = GameObjectFactory.CreateSingleText(canvasTransform, "ReplayMarquee", "", new Color(1f, 1f, 1f, 0.75f));
            _replayIndicatorMarquee.GetComponent<RectTransform>().sizeDelta = new Vector2(250, 60);
            _replayIndicatorMarquee.fontSize = 14;
            _replayIndicatorMarquee.transform.localPosition = _marqueeStartingPosition;
            _replayIndicatorMarquee.enableWordWrapping = true;
        }

        private static void SendReplayFileToServer()
        {
            var submitAttemptCount = 0;
            TrySubmitReplay(submitAttemptCount);
        }

        public static void TrySubmitReplay(int submitAttemptCount)
        {

            Plugin.Instance.StartCoroutine(TootTallyAPIService.WaitForSecondsCallback(submitAttemptCount * 6f, delegate
            {
                //Using replayUUID as a name
                Plugin.Instance.StartCoroutine(TootTallyAPIService.SubmitReplay(TootTallyAccounts.Plugin.GetAPIKey, _replayUUID + ".ttr", _replayUUID, (replaySubmissionReply, retry) =>
                {
                    if (replaySubmissionReply == null && retry)
                    {
                        submitAttemptCount++;
                        Plugin.LogInfo($"Replay failed to submit, attempt #{submitAttemptCount}...");
                        if (submitAttemptCount <= 3) // 3 extra attempts, delayed by 3 seconds each
                            TrySubmitReplay(submitAttemptCount);
                        else
                        {
                            Plugin.LogInfo($"Replay failed to submit after {submitAttemptCount} attempts, skipping replay submission.");
                            _loadingSwirly?.Dispose();
                            if (_tootTallyScorePanel != null)
                                GameObjectFactory.CreateSingleText(_tootTallyScorePanel.transform, "TextMain", "Score submission disabled for that map.");
                        }
                        return;
                    }
                    else
                    {
                        OnReplaySubmittedRequestSuccess(replaySubmissionReply);
                        return;
                    }
                }));
            }));
        }

        public static void OnReplaySubmittedRequestSuccess(ReplaySubmissionReply replay)
        {
            if (replay.tt != 0)
            {
                _loadingSwirly?.Dispose();
                var rankDiff = TootTallyUser.userInfo.rank - replay.ranking;
                var displayMessage = "Replay submitted." + (replay.isBestPlay ? " New Personal best!\n" : "\n");
                displayMessage += $"#{replay.position} {replay.tt:0.00}tt\n";
                if (replay.isBestPlay)
                    displayMessage += $"Rank: {TootTallyUser.userInfo.rank} -> {replay.ranking} (+{rankDiff})";
                TootTallyNotifManager.DisplayNotif(displayMessage);
                if (_tootTallyScorePanel == null) return;
                GameObjectFactory.CreateSingleText(_tootTallyScorePanel.transform, "TextSubmit", "Replay submitted." + (replay.isBestPlay ? " New Personal best!" : ""));
                if (!replay.isBestPlay)
                    GameObjectFactory.CreateSingleText(_tootTallyScorePanel.transform, "TextPosition", $"{replay.tt:0.00}tt");
                else
                {
                    GameObjectFactory.CreateSingleText(_tootTallyScorePanel.transform, "TextPosition", $"#{replay.position} {replay.tt:0.00}tt");
                    var color =
                        rankDiff > 0 ? "\"green\">-" :
                        rankDiff < 0 ? "\"red\">+" : "\"white\">";
                    GameObjectFactory.CreateSingleText(_tootTallyScorePanel.transform, "TextRank", $"Global Rank: {TootTallyUser.userInfo.rank} -> {replay.ranking} (<color={color}{rankDiff}</color>)");
                }
            }
            else
            {
                _loadingSwirly?.Dispose();

                if (_tootTallyScorePanel == null) return;
                GameObjectFactory.CreateSingleText(_tootTallyScorePanel.transform, "TextMain", "Map not rated, no data found.");
                GameObjectFactory.CreateSingleText(_tootTallyScorePanel.transform, "TextPosition", $"Score position: #{replay.position}");
            }
        }

        public static void OnReplayingStop()
        {
            _replayFileName = null;
            GlobalVariables.localsave.tracks_played--;
            Time.timeScale = 1f;
            _replayManagerState = ReplayManagerState.None;
            Plugin.LogInfo("Replay finished");
        }

        private static void HidePauseWarning()
        {
            TootTallyAnimationManager.AddNewScaleAnimation(_toottallyPauseWarning, new Vector3(0, 0, 1), .8f, new SecondDegreeDynamicsAnimation(1.5f, .9f, 1f));
        }

        public static void OnPauseAddReplayButton(PauseCanvasController __instance)
        {
            TootTallyAnimationManager.AddNewScaleAnimation(_toottallyPauseWarning, Vector3.one, .8f, new SecondDegreeDynamicsAnimation(1.5f, .9f, 1f));
            __instance.panelrect.sizeDelta = new Vector2(290, 220);
            GameObject exitbtn = __instance.panelobj.transform.Find("buttons/ButtonRetry").gameObject;
            GameObject replayBtn = GameObject.Instantiate(exitbtn, __instance.panelobj.transform.Find("buttons"));

            replayBtn.name = "ButtonReplay";
            replayBtn.GetComponent<RectTransform>().anchoredPosition = new Vector2(30, -121);
            replayBtn.GetComponent<Button>().onClick = new Button.ButtonClickedEvent();
            replayBtn.GetComponent<Button>().onClick.AddListener(() =>
            {
                //TootTallyNotifManager.DisplayNotif("Temp Replays currently under maintenance.", Color.yellow);
                _replayFileName = "TempReplay";
                _replay.SetUsernameAndSongName(TootTallyUser.userInfo.username, GlobalVariables.chosen_track_data.trackname_long);
                Plugin.LogInfo("TempReplay Loaded");
                _currentGCInstance.pauseRetryLevel();
            });
            Text replayText = replayBtn.transform.Find("RETRY").GetComponent<Text>();
            replayText.name = "ReplayText";
            replayText.supportRichText = true;
            replayText.text = "View Replay";
            replayText.alignment = TextAnchor.MiddleCenter;
            replayText.GetComponent<RectTransform>().anchoredPosition = Vector2.zero;
            replayText.GetComponent<RectTransform>().sizeDelta = new Vector2(205, 44);

            EventTrigger replayBtnEvent = replayBtn.AddComponent<EventTrigger>();
            EventTrigger.Entry pointerEnterEvent = new EventTrigger.Entry();
            pointerEnterEvent.eventID = EventTriggerType.PointerEnter;
            pointerEnterEvent.callback.AddListener((data) => OnPauseMenuButtonOver(__instance, new object[] { 3 }));
            replayBtnEvent.triggers.Add(pointerEnterEvent);
            _pauseArrowDestination = new Vector2(28, -37);
        }

        [HarmonyPatch(typeof(PauseCanvasController), nameof(PauseCanvasController.mouseOverButton))]
        [HarmonyPrefix]
        public static bool OnPauseMenuButtonOver(PauseCanvasController __instance, object[] __args)
        {
            _pausePointerAnimation.SetStartVector(__instance.pausearrowr.anchoredPosition);
            _pauseArrowDestination = new Vector2(25, -46 * ((int)__args[0] - 1) - 73);
            return false;
        }

        public static void OnPauseChangeButtonText(PauseCanvasController __instance)
        {
            GameObject resumebtn = __instance.panelobj.transform.Find("buttons/ButtonResume").gameObject;
            resumebtn.transform.Find("RESUME").GetComponent<Text>().text = "Resume Replay";

            GameObject exitbtn = __instance.panelobj.transform.Find("buttons/ButtonExit").gameObject;
            exitbtn.transform.Find("EXIT").GetComponent<Text>().text = "Exit Replay";

            GameObject retrybtn = __instance.panelobj.transform.Find("buttons/ButtonRetry").gameObject;
            retrybtn.transform.Find("RETRY").GetComponent<Text>().text = "Restart Replay";
            _pauseArrowDestination = new Vector2(28, -37);
        }

        public enum ReplayManagerState
        {
            None,
            Paused,
            Recording,
            Replaying,
            Spectating
        }
    }
}
