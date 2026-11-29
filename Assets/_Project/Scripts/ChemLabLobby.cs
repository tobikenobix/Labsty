using System.Collections.Generic;
using System.Linq;
using TMPro;
using Unity.XR.CoreUtils;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using K = ChemLab.ChemLabUIKit;

namespace ChemLab
{
    /// <summary>
    /// Scene 1: the briefing room before the lab, and where a run's results are shown after it. Start panel (language,
    /// dominant hand, hazard choice and Start Lab) and safety posters. Start Lab first asks for the student ID on a
    /// keypad, then opens the practice room (ChemLabTutorial), which leads into the lab. When the lab hands back
    /// (ChemLabRun.ShowResults), the report card takes the start panel's place and the leaderboard stands beside it.
    /// </summary>
    public class ChemLabLobby : MonoBehaviour
    {
        public Transform mainPanelAnchor;
        [Tooltip("Where the leaderboard stands while a run's results are shown.")]
        [UnityEngine.Serialization.FormerlySerializedAs("teachingPanelAnchor")]
        public Transform leaderboardAnchor;
        [Tooltip("Wall posters, in order: chemicals warning, no food or drink, lab coat and glasses, eyewash.")]
        public Transform[] posterAnchors;

        Canvas main, hazards, idPad;
        ChemLabEndScreen report;   // set while a run's results are shown
        TextMeshProUGUI sub, perRunCaption, idText, phoneLine;
        HazardData[] allHazards;
        LabConfig config;   // reloaded when the phone changes the setup (time limit in the subtitle)
        readonly List<(string id, RectTransform sign, TextMeshProUGUI title, TextMeshProUGUI off, Image critical, bool mandatory)> hzRows =
            new List<(string, RectTransform, TextMeshProUGUI, TextMeshProUGUI, Image, bool)>();
        readonly Button[] countBtns = new Button[10];
        bool HazardsOpen => hazards != null && hazards.gameObject.activeSelf;
        bool IdOpen => idPad != null && idPad.gameObject.activeSelf;
        Button idGo;
        readonly Button[] langBtns = new Button[4];
        readonly Button[] handBtns = new Button[2];
        Button devBtn;
        static readonly string[] Langs = { "DE", "FR", "IT", "EN" };
        static Pose? rigPose;   // carried over the language / hand reload so the view stays where the player turned it

        void Awake()
        {
            RestoreRig();
            bool results = ChemLabRun.ShowResults && ChemLabRun.LastResult != null;
            ChemLabRun.ShowResults = false;   // Back to lobby reloads the scene into the start panel
            if (!results) ChemLabRun.StudentId = "";   // every visit to the start panel asks again, so the next student never inherits an ID
            config = LabConfig.Load();
            allHazards = config.hazards;
            BuildMain();
            BuildPosters();
            BuildWallLogo();
            BuildHazards();
            BuildIdPad();
            var labels = new List<ChemLabControllerLabels.Item>
            {
                new ChemLabControllerLabels.Item(false, "Button_B", "B", L10n.T("lbl.close")),
                new ChemLabControllerLabels.Item(false, "ThumbStick", null, L10n.T("lbl.stick")),
                new ChemLabControllerLabels.Item(false, "Trigger", null, L10n.T("lbl.trigger")),
                new ChemLabControllerLabels.Item(true, "ThumbStick", null, L10n.T("lbl.stick")),
                new ChemLabControllerLabels.Item(true, "Trigger", null, L10n.T("lbl.trigger")),
            };
            if (!results) labels.Insert(1, new ChemLabControllerLabels.Item(false, "Button_A", "A", L10n.T("lbl.submitStart")));   // A does nothing on the report
            ChemLabControllerLabels.Create(labels.ToArray());
            RefreshLanguage();
            RefreshHazards();
            RefreshPhoneLine();
            ChemLabRun.SettingsChanged += OnRemoteSettings;
            ChemLabRemote.AddressChanged += RefreshPhoneLine;
            if (results) ShowReport();
        }

        void OnDestroy()
        {
            ChemLabRun.SettingsChanged -= OnRemoteSettings;
            ChemLabRemote.AddressChanged -= RefreshPhoneLine;
        }

        /// <summary>The phone changed the setup (ChemLabRemote): repaint the hazard plate, the dev button and the subtitle.</summary>
        void OnRemoteSettings()
        {
            config = LabConfig.Load();
            RefreshHazards();
            RefreshLanguage();
        }

        /// <summary>"Phone setup  http://192.168.1.23:8080 - PIN 4821" on the hazard plate, for the supervisor.</summary>
        void RefreshPhoneLine()
        {
            if (phoneLine == null) return;
            string title = L10n.TOr("hz.phone", "Phone setup");
            phoneLine.text =
                !ChemLabRemote.Running ? $"<b>{title}</b>  {L10n.TOr("hz.phonePort", "off: port 8080 is in use")}" :
                ChemLabRemote.Address != null ? $"<b>{title}</b>  {ChemLabRemote.Address}  - PIN <b>{ChemLabRemote.Pin}</b>" :
                $"<b>{title}</b>  {L10n.TOr("hz.phoneOff", "connect the headset to Wi-Fi")}";
        }

        /// <summary>The report card on the start panel's stand (one plate in front at a time) and the leaderboard beside it.</summary>
        void ShowReport()
        {
            main.gameObject.SetActive(false);
            report = gameObject.AddComponent<ChemLabEndScreen>();
            report.resultsAnchor = mainPanelAnchor;
            report.leaderboardAnchor = leaderboardAnchor;
        }

        void OnEnable()
        {
            ChemLabControls.Confirm += StartLab;
            ChemLabControls.Back += Back;
        }

        void OnDisable()
        {
            ChemLabControls.Confirm -= StartLab;
            ChemLabControls.Back -= Back;
        }

        void Back()
        {
            if (IdOpen) CloseIdPad();
            else CloseHazards();
        }

        void StartLab()
        {
            if (HazardsOpen || report != null) return;   // A doesn't start the lab from behind another panel, nor throw the report away
            if (!IdOpen) { OpenIdPad(); return; }   // Start Lab asks for the student ID first
            if (idDraft.Length == 0) return;
            ChemLabRun.StudentId = idDraft;
            if (Application.CanStreamedLevelBeLoaded(ChemLabRun.TutorialScene)) SceneManager.LoadScene(ChemLabRun.TutorialScene);
            else Debug.LogWarning("[ChemLab] Tutorial scene not in Build Settings. Run Chemistry Lab > Build Tutorial Scene.");
        }

        void SetLanguage(string lang)
        {
            if (lang == ChemLabRun.Language) return;
            L10n.Set(lang);
            ReloadLobby();   // ponytail: a reload rebuilds every code-built panel in the new language
        }

        /// <summary>Left-handed mode swaps controllers for the task panel and the face buttons; a reload rebuilds labels and bindings.</summary>
        void SetHand(bool left)
        {
            if (left == ChemLabRun.LeftHanded) return;
            ChemLabRun.SetLeftHanded(left);
            ReloadLobby();
        }

        /// <summary>Reload the lobby but keep the rig where it is: the fresh rig would otherwise undo snap turns and teleports.</summary>
        void ReloadLobby()
        {
            var o = FindFirstObjectByType<XROrigin>();
            if (o != null) rigPose = new Pose(o.transform.position, o.transform.rotation);
            SceneManager.LoadScene(ChemLabRun.LobbyScene);
        }

        static void RestoreRig()
        {
            var o = rigPose.HasValue ? FindFirstObjectByType<XROrigin>() : null;
            if (o != null)
            {
                var cc = o.GetComponent<CharacterController>();   // a CharacterController would snap the rig back
                if (cc != null) cc.enabled = false;
                o.transform.SetPositionAndRotation(rigPose.Value.position, rigPose.Value.rotation);
                if (cc != null) cc.enabled = true;
            }
            rigPose = null;   // only the reload reuses it; arriving from the lab spawns normally
        }

        void RefreshLanguage()
        {
            void Paint(Button b, bool on)
            {
                K.SetButtonColor(b, on ? K.Accent : K.Bg);
                K.ButtonLabel(b).color = on ? Color.white : K.Text;
                b.transform.Find("Outline").gameObject.SetActive(!on);
            }
            for (int i = 0; i < 4; i++) Paint(langBtns[i], Langs[i] == ChemLabRun.Language);
            for (int i = 0; i < 2; i++) Paint(handBtns[i], (i == 1) == ChemLabRun.LeftHanded);
            if (devBtn != null) Paint(devBtn, ChemLabRun.DeveloperMode);
        }

        /// <summary>Developer mode: the lab highlights hazards and shows their placement zones, and the run is not exported.</summary>
        void ToggleDeveloperMode()
        {
            ChemLabRun.DeveloperMode = !ChemLabRun.DeveloperMode;
            RefreshLanguage();
        }

        // ================= builders =================

        /// <summary>Start panel (1100 x 600): title, one row of settings (language | dominant hand | hazards), what comes next, Start Lab.</summary>
        void BuildMain()
        {
            main = K.Panel(transform, "Panel_Lobby", new Vector2(1100, 600), MainScale);
            // the Labsty logo heads the plate in place of a title (72 high, left edge on the text column)
            var logo = Resources.Load<Sprite>("ChemLab/LabstyLogo");
            if (logo != null)
            {
                float w = 72f * logo.rect.width / logo.rect.height;
                K.Img(main.transform, "Logo", new Vector2(-490 + w / 2f, 194), new Vector2(w, 72), Color.white, logo).raycastTarget = false;
            }
            sub = K.Label(main.transform, "Sub", "", new Vector2(0, 118), new Vector2(980, 40), 28, K.TextDim, TextAlignmentOptions.Left);

            K.Label(main.transform, "LangTitle", L10n.T("lobby.language"), new Vector2(0, 50), new Vector2(980, 34), 22, K.TextDim, TextAlignmentOptions.Left, FontStyles.Bold);
            // one row, three columns: language | dominant hand | hazards
            for (int i = 0; i < 4; i++)
            {
                string lang = Langs[i];
                langBtns[i] = K.Button(main.transform, "Lang_" + lang, lang, new Vector2(-440 + i * 112, -5), new Vector2(100, 64), K.Style.Ghost, () => SetLanguage(lang), 28);
            }
            K.Label(main.transform, "HandTitle", L10n.T("lobby.hand"), new Vector2(100, 50), new Vector2(260, 34), 22, K.TextDim, TextAlignmentOptions.Left, FontStyles.Bold);
            for (int i = 0; i < 2; i++)
            {
                bool left = i == 1;
                handBtns[i] = K.Button(main.transform, left ? "Hand_Left" : "Hand_Right", L10n.T(left ? "lobby.handLeft" : "lobby.handRight"),
                    new Vector2(32.5f + i * 135, -5), new Vector2(125, 64), K.Style.Ghost, () => SetHand(left), 28);
                K.FitOneLine(K.ButtonLabel(handBtns[i]), 20);
            }
            K.Label(main.transform, "HazardsTitle", L10n.T("lobby.hazards"), new Vector2(370, 50), new Vector2(240, 34), 22, K.TextDim, TextAlignmentOptions.Left, FontStyles.Bold);
            var choose = K.Button(main.transform, "ChooseHazards", L10n.T("lobby.chooseHazards"), new Vector2(370, -5), new Vector2(240, 64), K.Style.Ghost, OpenHazards, 28);
            K.FitOneLine(K.ButtonLabel(choose), 20);

            K.Img(main.transform, "Rule", new Vector2(0, -68), new Vector2(980, 2), K.Rule).raycastTarget = false;
            var next = K.Label(main.transform, "Next", L10n.T("lobby.next"), new Vector2(0, -120), new Vector2(980, 76), 28, K.Text, TextAlignmentOptions.MidlineLeft);
            next.enableAutoSizing = true; next.fontSizeMin = 22; next.fontSizeMax = 28;
            K.Button(main.transform, "StartLab", L10n.T("lobby.start"), new Vector2(0, -225), new Vector2(980, 84), K.Style.Primary, StartLab, 36);

            if (mainPanelAnchor != null) main.transform.SetPositionAndRotation(mainPanelAnchor.position, mainPanelAnchor.rotation);
        }

        /// <summary>
        /// "Choose hazards" plate (1100 x 1160): two columns of ruled hazard rows (whole row toggles), the 1-10 count
        /// in the language-button pattern, a legend for the safety-critical disc, the phone setup line, and Switch all on / Close (B).
        /// It takes the start panel's place while open, so two plates never overlap in depth.
        /// </summary>
        void BuildHazards()
        {
            var size = new Vector2(1100, 1160);
            hazards = K.Panel(transform, "Panel_Hazards", size);
            var t = hazards.transform;
            K.Label(t, "Title", L10n.T("hz.title"), new Vector2(0, 498), new Vector2(1000, 64), 52, K.Text, TextAlignmentOptions.Left, FontStyles.Bold);
            K.Label(t, "Sub", L10n.T("hz.sub"), new Vector2(0, 434), new Vector2(1000, 64), 28, K.TextDim, TextAlignmentOptions.TopLeft);   // two lines for longer languages
            K.Label(t, "PoolTitle", L10n.T("hz.pool"), new Vector2(0, 375), new Vector2(1000, 34), 22, K.TextDim, TextAlignmentOptions.Left, FontStyles.Bold);
            K.Img(t, "RuleTop", new Vector2(0, 349), new Vector2(1000, 2), K.Rule).raycastTarget = false;

            for (int i = 0; i < allHazards.Length && i < 10; i++)
            {
                var h = allHazards[i];
                var pos = new Vector2(i < 5 ? -257.5f : 257.5f, 306 - (i % 5) * 84);
                var bg = K.Img(t, "Hazard_" + h.id, pos, new Vector2(485, 82), K.Bg, K.Rounded);
                bg.pixelsPerUnitMultiplier = 1.5f;
                var btn = bg.gameObject.AddComponent<Button>();
                K.Tint(btn);
                string id = h.id;
                btn.onClick.AddListener(() => ToggleHazard(id));
                btn.onClick.AddListener(() => ChemLabAudio.Click());
                var sign = K.WarningSign(bg.transform, new Vector2(-214.5f, 0), 52f);
                var title = K.Label(bg.transform, "Title", h.title, new Vector2(-10.5f, 0), new Vector2(316, 80), 28, K.Text, TextAlignmentOptions.MidlineLeft, FontStyles.Bold);
                title.enableAutoSizing = true; title.fontSizeMin = 24; title.fontSizeMax = 28;
                var off = K.FitOneLine(K.Label(bg.transform, "Off", L10n.T("hz.off"), new Vector2(197.5f, 0), new Vector2(90, 40), 24, K.TextDim, TextAlignmentOptions.Right, FontStyles.Bold), 16);
                var crit = h.mandatoryCritical ? K.SignDisc(bg.transform, "Critical", new Vector2(225.5f, 0), 34, K.Bad, check: false) : null;
                K.Img(t, "Rule_" + h.id, pos + new Vector2(0, -42), new Vector2(485, 2), K.Rule).raycastTarget = false;
                hzRows.Add((id, sign, title, off, crit, h.mandatoryCritical));
            }

            K.Label(t, "CountTitle", L10n.T("hz.perRun"), new Vector2(0, -129), new Vector2(1000, 34), 22, K.TextDim, TextAlignmentOptions.Left, FontStyles.Bold);
            for (int n = 1; n <= 10; n++)
            {
                int count = n;
                countBtns[n - 1] = K.Button(t, "Count_" + n, n.ToString(), new Vector2(-454 + (n - 1) * 101, -196), new Vector2(88, 72), K.Style.Ghost, () => SetHazardsPerRun(count), 32);
            }
            perRunCaption = K.Label(t, "CountCaption", "", new Vector2(0, -273), new Vector2(1000, 40), 28, K.TextDim, TextAlignmentOptions.Left);
            K.SignDisc(t, "LegendDisc", new Vector2(-484, -322), 32, K.Bad, check: false);
            K.Label(t, "Legend", L10n.T("hz.legend"), new Vector2(23, -322), new Vector2(954, 40), 28, K.Text, TextAlignmentOptions.Left);

            // phone setup address and PIN (ChemLabRemote), between the legend and the button row
            K.Img(t, "RulePhone", new Vector2(0, -366), new Vector2(1000, 2), K.Rule).raycastTarget = false;
            phoneLine = K.FitOneLine(K.Label(t, "PhoneSetup", "", new Vector2(0, -405), new Vector2(1000, 40), 26, K.TextDim, TextAlignmentOptions.Left), 18);
            K.Button(t, "SwitchAllOn", L10n.T("hz.allOn"), new Vector2(-335, -498), new Vector2(330, 72), K.Style.Ghost, SwitchAllHazardsOn);
            devBtn = K.Button(t, "DeveloperMode", L10n.T("lobby.devMode"), new Vector2(0, -498), new Vector2(330, 72), K.Style.Ghost, ToggleDeveloperMode);
            K.FitOneLine(K.ButtonLabel(devBtn), 20);
            K.Button(t, "Close", L10n.T("common.close"), new Vector2(335, -498), new Vector2(330, 72), K.Style.Ghost, CloseHazards, key: "B");
            hazards.gameObject.SetActive(false);
        }

        // ================= student id keypad =================

        // Panel scale for ~0.92 deg body-text x-height at the anchor's 1.05 m (builder places it).
        const float MainScale = 0.00115f;
        const int MaxIdDigits = 12;
        string idDraft = "";

        /// <summary>
        /// "Enter your student ID" plate (same size as the start panel, which it replaces while open): a read-out,
        /// digits 1-0 in two rows, Delete, Close (B) and Confirm and start (A). Opened by Start Lab.
        /// </summary>
        void BuildIdPad()
        {
            var size = new Vector2(1100, 900);
            idPad = K.Panel(transform, "Panel_StudentId", size, MainScale);
            var t = idPad.transform;
            K.Label(t, "Kicker", L10n.T("lobby.idKicker"), new Vector2(0, 385), new Vector2(980, 40), 24, K.Accent, TextAlignmentOptions.Left, FontStyles.Bold);
            K.FitOneLine(K.Label(t, "Title", L10n.T("lobby.idTitle"), new Vector2(0, 325), new Vector2(980, 80), 56, K.Text, TextAlignmentOptions.Left, FontStyles.Bold), 40);
            K.FitOneLine(K.Label(t, "Hint", L10n.T("lobby.idHint"), new Vector2(0, 258), new Vector2(980, 40), 28, K.TextDim, TextAlignmentOptions.Left), 22);

            var box = K.Img(t, "Display", new Vector2(0, 160), new Vector2(980, 110), K.Bg, K.Rounded);
            box.raycastTarget = false;
            K.Outline(box.transform, new Vector2(980, 110), K.Accent, 1.5f);
            idText = K.Label(box.transform, "Digits", "", Vector2.zero, new Vector2(920, 100), 64, K.Text, TextAlignmentOptions.MidlineLeft, FontStyles.Bold);
            idText.characterSpacing = 12f;

            for (int i = 0; i < 10; i++)
            {
                string d = ((i + 1) % 10).ToString();   // 1 2 3 4 5 / 6 7 8 9 0
                K.Button(t, "Digit_" + d, d, new Vector2(-392 + (i % 5) * 196, 15 - (i / 5) * 128), new Vector2(180, 112), K.Style.Ghost, () => TypeDigit(d), 52);
            }
            K.Button(t, "Delete", L10n.T("lobby.idDelete"), new Vector2(-250, -245), new Vector2(480, 84), K.Style.Ghost, DeleteDigit, 30);
            K.Button(t, "Close", L10n.T("common.close"), new Vector2(250, -245), new Vector2(480, 84), K.Style.Ghost, CloseIdPad, 30, key: "B");
            idGo = K.Button(t, "Confirm", L10n.T("lobby.idConfirm"), new Vector2(0, -375), new Vector2(980, 84), K.Style.Primary, StartLab, 36, key: "A");
            idPad.gameObject.SetActive(false);
        }

        void OpenIdPad()
        {
            idDraft = "";
            RefreshId();
            idPad.transform.SetPositionAndRotation(main.transform.position, main.transform.rotation);
            main.gameObject.SetActive(false);
            idPad.gameObject.SetActive(true);
        }

        void CloseIdPad()
        {
            if (!IdOpen) return;
            idPad.gameObject.SetActive(false);
            main.gameObject.SetActive(true);
        }

        void TypeDigit(string d)
        {
            if (idDraft.Length < MaxIdDigits) idDraft += d;
            RefreshId();
        }

        void DeleteDigit()
        {
            if (idDraft.Length > 0) idDraft = idDraft.Substring(0, idDraft.Length - 1);
            RefreshId();
        }

        void RefreshId()
        {
            idText.text = idDraft.Length > 0 ? idDraft + $"<color={K.Hex(K.Accent)}>_</color>" : $"<color={K.Hex(K.TextDim)}>_</color>";
            idGo.interactable = idDraft.Length > 0;
            K.SetButtonColor(idGo, idDraft.Length > 0 ? K.Ok : K.SurfaceHi);
        }

        void OpenHazards()
        {
            hazards.transform.SetPositionAndRotation(main.transform.position, main.transform.rotation);
            main.gameObject.SetActive(false);
            hazards.gameObject.SetActive(true);
        }

        void CloseHazards()
        {
            if (!HazardsOpen) return;
            hazards.gameObject.SetActive(false);
            main.gameObject.SetActive(true);
        }

        void ToggleHazard(string id)
        {
            if (!ChemLabRun.SetHazardOn(id, ChemLabRun.DisabledHazards.Contains(id), allHazards))
            {
                perRunCaption.text = $"<color={K.Hex(K.Bad)}><b>{L10n.T("hz.lastOn")}</b></color>";
                return;
            }
            ChemLabRun.SaveHazardSettings();
            RefreshHazards();
        }

        void SetHazardsPerRun(int n)
        {
            ChemLabRun.HazardsPerRun = n;
            ChemLabRun.SaveHazardSettings();
            RefreshHazards();
        }

        void SwitchAllHazardsOn()
        {
            ChemLabRun.DisabledHazards.Clear();
            ChemLabRun.SaveHazardSettings();
            RefreshHazards();
        }

        /// <summary>Row signs, count buttons, caption and the start panel subtitle follow the saved settings.</summary>
        void RefreshHazards()
        {
            int on = allHazards.Count(h => !ChemLabRun.DisabledHazards.Contains(h.id));
            int perRun = Mathf.Clamp(ChemLabRun.HazardsPerRun, 1, Mathf.Max(1, on));
            foreach (var r in hzRows)
            {
                bool isOn = !ChemLabRun.DisabledHazards.Contains(r.id);
                // on = yellow warning triangle; off = empty outlined triangle, dimmed title and the word OFF
                r.sign.GetComponent<Image>().color = isOn ? K.Warn : K.Bg;
                r.sign.Find("Rim").GetComponent<Image>().color = isOn ? K.Text : K.TextDim;
                r.sign.Find("Mark").gameObject.SetActive(isOn);
                r.title.color = isOn ? K.Text : K.TextDim;
                r.off.gameObject.SetActive(!isOn);
                if (r.critical != null) r.critical.rectTransform.anchoredPosition = new Vector2(isOn ? 225.5f : 127.5f, 0);
                // the title takes the row up to whatever sits at its right end (critical disc and/or OFF)
                float right = (r.critical != null ? (isOn ? 208.5f : 110.5f) : (isOn ? 242.5f : 152.5f)) - 12f, left = -168.5f;
                r.title.rectTransform.sizeDelta = new Vector2(right - left, 80);
                r.title.rectTransform.anchoredPosition = new Vector2((left + right) / 2f, 0);
            }
            for (int n = 1; n <= 10; n++)
            {
                var b = countBtns[n - 1];
                bool chosen = n == perRun, available = n <= on;
                b.interactable = available;
                K.SetButtonColor(b, chosen ? K.Accent : available ? K.Bg : K.Surface);
                b.transform.Find("Outline").gameObject.SetActive(available && !chosen);
                K.ButtonLabel(b).color = chosen ? Color.white : available ? K.Text : new Color(0.42f, 0.42f, 0.396f);   // #6B6B65, 4.6:1 on Surface
            }
            perRunCaption.text = L10n.T("hz.caption", perRun, on);
            sub.text = L10n.T("lobby.sub", perRun, ChemLabRun.Minutes(config));
        }

        static readonly string[] PosterKeys = { "poster.chem", "poster.food", "poster.ppe", "poster.eyewash" };

        /// <summary>Safety signs on the walls (set dressing): an ISO-style sign above a caption, on enamel plates.</summary>
        void BuildPosters()
        {
            if (posterAnchors == null) return;
            for (int i = 0; i < posterAnchors.Length && i < PosterKeys.Length; i++)
            {
                if (posterAnchors[i] == null) continue;
                var p = K.Panel(transform, "Poster" + i, new Vector2(500, 640), 0.0012f, accentLine: false, blocksRays: false);
                var t = p.transform;
                var sign = new Vector2(0, 90);
                switch (i)
                {
                    case 0: K.WarningSign(t, sign, 330f); break;
                    case 1:   // a cup behind the red prohibition ring
                        K.Img(t, "Cup", sign + new Vector2(-12, -10), new Vector2(110, 140), K.Text, K.Rounded).pixelsPerUnitMultiplier = 3f;
                        K.Img(t, "Handle", sign + new Vector2(62, 0), new Vector2(64, 64), K.Text, K.Ring);
                        K.Img(t, "Prohibited", sign, new Vector2(330, 330), K.Bad, K.Prohibition);
                        break;
                    case 2: K.SignDisc(t, "Mandatory", sign, 330f, K.Accent, check: false, info: true); break;
                    default:   // safe-condition sign: green square, white cross
                        K.Img(t, "Safe", sign, new Vector2(320, 320), K.Ok, K.Rounded).pixelsPerUnitMultiplier = 0.6f;
                        K.Img(t, "CrossV", sign, new Vector2(70, 220), Color.white);
                        K.Img(t, "CrossH", sign, new Vector2(220, 70), Color.white);
                        break;
                }
                var cap = K.Label(t, "Caption", L10n.T(PosterKeys[i]), new Vector2(0, -205), new Vector2(440, 170), 52, K.Text, TextAlignmentOptions.Center, FontStyles.Bold);
                cap.enableAutoSizing = true; cap.fontSizeMin = 32; cap.fontSizeMax = 52;
                p.transform.SetPositionAndRotation(posterAnchors[i].position, posterAnchors[i].rotation);
            }
        }

        /// <summary>The Labsty logo, 1.6 m wide, on the north wall above the light wall, in place of the "LAB SAFETY TRAINING" lettering.</summary>
        static void BuildWallLogo()
        {
            var brand = GameObject.Find("Environment/Brand");
            var logo = Resources.Load<Sprite>("ChemLab/LabstyLogo");
            if (brand == null || logo == null) return;
            brand.SetActive(false);
            var sr = new GameObject("WallLogo").AddComponent<SpriteRenderer>();
            sr.sprite = logo;
            var p = brand.transform.position;
            sr.transform.SetPositionAndRotation(new Vector3(p.x, 2.8f, p.z), brand.transform.rotation);   // between the light wall (top 2.6 m) and the ceiling (3.0 m)
            sr.transform.localScale = Vector3.one * (1.6f / logo.bounds.size.x);
        }

        /// <summary>A stylised Quest controller drawn with UI shapes, trigger highlighted.</summary>
        public static RectTransform ControllerGraphic(Transform parent, Vector2 pos, float scale)
        {
            var root = new GameObject("ControllerGraphic", typeof(RectTransform)).GetComponent<RectTransform>();
            root.SetParent(parent, false);
            root.anchoredPosition = pos;
            root.localScale = Vector3.one * scale;

            Image I(string n, Vector2 p, Vector2 s, Color c, Sprite sp) { var i = K.Img(root, n, p, s, c, sp); i.raycastTarget = false; return i; }
            I("Ring", new Vector2(0, 40), new Vector2(250, 250), K.Surface, K.Circle);
            I("RingInner", new Vector2(0, 40), new Vector2(214, 214), K.Bg, K.Circle);
            I("Face", new Vector2(10, 20), new Vector2(170, 150), K.Surface, K.Rounded);
            I("Handle", new Vector2(-20, -110), new Vector2(110, 190), K.Surface, K.Rounded);
            I("Grip", new Vector2(-82, -95), new Vector2(26, 110), K.SurfaceHi, K.Rounded);
            I("Stick", new Vector2(-30, 45), new Vector2(54, 54), K.SurfaceHi, K.Circle);
            I("StickTop", new Vector2(-30, 45), new Vector2(34, 34), new Color(0.24f, 0.29f, 0.37f), K.Circle);
            I("BtnA", new Vector2(45, 5), new Vector2(36, 36), K.SurfaceHi, K.Circle);
            I("BtnB", new Vector2(65, 50), new Vector2(36, 36), K.SurfaceHi, K.Circle);
            var trig = I("Trigger", new Vector2(40, 150), new Vector2(110, 46), K.Accent, K.Rounded);
            var glow = I("TriggerGlow", new Vector2(40, 150), new Vector2(140, 74), new Color(K.Accent.r, K.Accent.g, K.Accent.b, 0.25f), K.Rounded);
            glow.transform.SetSiblingIndex(trig.transform.GetSiblingIndex());

            K.Label(root, "LTrigger", L10n.T("ctrl.trigger"), new Vector2(175, 150), new Vector2(160, 70), 24, K.Accent, TextAlignmentOptions.Left, FontStyles.Bold);
            K.Label(root, "LStick", L10n.T("ctrl.stick"), new Vector2(-170, 60), new Vector2(150, 70), 20, K.TextDim, TextAlignmentOptions.Right, FontStyles.Bold);
            K.Label(root, "LA", ChemLabRun.Btn("A"), new Vector2(45, 5), new Vector2(36, 36), 20, K.Text, TextAlignmentOptions.Center, FontStyles.Bold);
            K.Label(root, "LB", ChemLabRun.Btn("B"), new Vector2(65, 50), new Vector2(36, 36), 20, K.Text, TextAlignmentOptions.Center, FontStyles.Bold);
            return root;
        }
    }
}
