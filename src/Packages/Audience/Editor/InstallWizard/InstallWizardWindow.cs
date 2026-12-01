#nullable enable

using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace Immutable.Audience.Editor
{
    internal sealed class InstallWizardWindow : EditorWindow
    {
        private const string MenuPath = "Tools/Immutable/Audience/Install Wizard";
        private const string StatePrefix = "Immutable.Audience.InstallWizard.";

        private string _key = "";
        private string _serverUrl = "";
        private ConsentLevel _consent = ConsentLevel.Anonymous;
        private bool _showAdvanced;

        private Vector2 _scroll;
        private Task<ServerAnswer>? _pending;
        private ServerAnswer? _answer;
        private Task<ProjectScanResult>? _scanTask;
        private ProjectScanResult? _scan;
        private string? _scanError;
        private bool _scanPending;
        private string _createdPath = "";
        private string? _createError;
        private GUIStyle? _codeStyle;

        private bool KeyAndAddressOk =>
            InstallWizardLogic.CheckKey(_key).IsValid && InstallWizardLogic.CheckServerUrl(_serverUrl) == null;

        [MenuItem(MenuPath)]
        internal static void Open()
        {
            var window = GetWindow<InstallWizardWindow>();
            window.titleContent = new GUIContent("Audience Install");
            window.minSize = new Vector2(440f, 560f);
            window.Show();
        }

        // SessionState lives in memory for this Editor session, so these fields are not written into the project.
        private void OnEnable()
        {
            _key = SessionState.GetString(StatePrefix + "key", "");
            _serverUrl = SessionState.GetString(StatePrefix + "server", "");
            _consent = (ConsentLevel)SessionState.GetInt(StatePrefix + "consent", (int)ConsentLevel.Anonymous);
            _showAdvanced = SessionState.GetBool(StatePrefix + "advanced", false);
            _createdPath = SessionState.GetString(StatePrefix + "created", "");
            _createError = null;
            _scanError = null;

            // Runs on open and again after every script recompile, once the Asset Database is ready.
            _scanPending = true;
        }

        private void OnDisable()
        {
            SessionState.SetString(StatePrefix + "key", _key);
            SessionState.SetString(StatePrefix + "server", _serverUrl);
            SessionState.SetInt(StatePrefix + "consent", (int)_consent);
            SessionState.SetBool(StatePrefix + "advanced", _showAdvanced);
            SessionState.SetString(StatePrefix + "created", _createdPath);
        }

        private void OnInspectorUpdate()
        {
            CollectScan();

            if (_scanPending && !EditorApplication.isCompiling && !EditorApplication.isUpdating)
            {
                _scanPending = false;
                StartScan();
                Repaint();
            }

            if (_pending == null || !_pending.IsCompleted) return;

            _answer = _pending.IsFaulted
                ? InstallWizardLogic.Unreachable(
                    ServerAddress(),
                    _pending.Exception?.GetBaseException().Message ?? "The test message could not be sent.")
                : _pending.Result;
            _pending = null;
            Repaint();
        }

        private void OnGUI()
        {
            _scroll = EditorGUILayout.BeginScrollView(_scroll);

            EditorGUILayout.Space();
            EditorGUILayout.HelpBox(
                "Check your key, send a test message and add the code to your game. This window only changes your project if you click Create script for me.",
                MessageType.None);

            DrawKeyStep();
            DrawConsentStep();
            DrawTestStep();
            DrawInitStep();
            DrawCheckStep();

            EditorGUILayout.EndScrollView();
        }

        private void DrawKeyStep()
        {
            DrawHeading("1. Your key");

            EditorGUI.BeginChangeCheck();
            _key = EditorGUILayout.TextField("Publishable key", _key);
            if (EditorGUI.EndChangeCheck()) ClearTestResult();

            var keyCheck = InstallWizardLogic.CheckKey(_key);
            if (_key.Trim().Length > 0)
            {
                EditorGUILayout.HelpBox(
                    keyCheck.Message,
                    keyCheck.IsValid && !keyCheck.IsTestKey ? MessageType.Info : MessageType.Warning);
            }

            _showAdvanced = EditorGUILayout.Foldout(_showAdvanced, "Advanced", true);
            if (!_showAdvanced) return;

            EditorGUI.BeginChangeCheck();
            _serverUrl = EditorGUILayout.TextField("Server address", _serverUrl);
            if (EditorGUI.EndChangeCheck()) ClearTestResult();

            var urlProblem = InstallWizardLogic.CheckServerUrl(_serverUrl);
            if (urlProblem != null)
                EditorGUILayout.HelpBox(urlProblem, MessageType.Warning);
            else
                EditorGUILayout.LabelField("Leave blank to use the live server.", EditorStyles.miniLabel);
        }

        private void DrawConsentStep()
        {
            DrawHeading("2. Consent");
            _consent = (ConsentLevel)EditorGUILayout.EnumPopup("Consent level", _consent);
            EditorGUILayout.HelpBox(InstallWizardLogic.DescribeConsent(_consent), MessageType.None);
        }

        private void DrawTestStep()
        {
            DrawHeading("3. Test your key");
            EditorGUILayout.LabelField(
                "Sends one test message straight to the server. It carries a random one-off id and no player data.",
                EditorStyles.wordWrappedMiniLabel);

            using (new EditorGUI.DisabledScope(!KeyAndAddressOk || _pending != null))
            {
                if (GUILayout.Button("Send test message")) SendTest();
            }

            if (_pending != null)
            {
                EditorGUILayout.LabelField("Sending...", EditorStyles.miniLabel);
            }
            else if (_answer != null)
            {
                var text = _answer.Headline + "\n" + string.Join("\n", _answer.Details);
                EditorGUILayout.HelpBox(text, _answer.Accepted ? MessageType.Info : MessageType.Error);
            }
        }

        private void DrawInitStep()
        {
            DrawHeading("4. Add this to your game");

            // Without a key the code holds a placeholder that would send nothing useful and warn nobody.
            var keyOk = KeyAndAddressOk;
            if (!keyOk)
                EditorGUILayout.LabelField("Enter a valid key in step 1 first.", EditorStyles.miniLabel);

            EditorGUILayout.LabelField(
                "Option A: add this to code that already runs once when your game starts, before you track anything. Put the first line at the top of the file.",
                EditorStyles.wordWrappedMiniLabel);

            var snippet = InstallWizardLogic.BuildInitSnippet(_key, _consent, _serverUrl);
            DrawCode(snippet);

            using (new EditorGUI.DisabledScope(!keyOk))
            {
                if (GUILayout.Button("Copy code"))
                {
                    EditorGUIUtility.systemCopyBuffer = snippet;
                    ShowNotification(new GUIContent("Copied"));
                }
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField(
                $"Option B: no startup code yet? The wizard can create {InstallWizardLogic.SetupScriptPath}, a ready-made script that runs this once when your game starts. You can open and edit it afterwards.",
                EditorStyles.wordWrappedMiniLabel);

            using (new EditorGUI.DisabledScope(!keyOk))
            {
                if (GUILayout.Button("Create script for me"))
                {
                    CreateScript(InstallWizardLogic.BuildSetupScript(_key, _consent, _serverUrl));

                    // A dialog and an import inside OnGUI can leave the layout out of step, so end this pass.
                    GUIUtility.ExitGUI();
                }
            }

            if (!string.IsNullOrEmpty(_createError))
            {
                EditorGUILayout.HelpBox(_createError, MessageType.Error);
            }
            else if (_createdPath.Length > 0 && File.Exists(ProjectScripts.ToDiskPath(_createdPath)))
            {
                EditorGUILayout.HelpBox(
                    $"Created {_createdPath}. You can move it to any normal folder in Assets, but not one called Editor.",
                    MessageType.Info);
            }
        }

        private void DrawCode(string code)
        {
            _codeStyle ??= new GUIStyle(EditorStyles.textArea) { wordWrap = true };
            var height = _codeStyle.CalcHeight(new GUIContent(code), EditorGUIUtility.currentViewWidth - 28f);
            EditorGUILayout.SelectableLabel(code, _codeStyle, GUILayout.Height(height));
        }

        // The only place the wizard writes to the project, and only when the button is clicked.
        private void CreateScript(string script)
        {
            _createError = null;
            var path = InstallWizardLogic.SetupScriptPath;
            var diskPath = ProjectScripts.ToDiskPath(path);

            // A moved copy still declares the class, and a second one stops the project compiling.
            var existing = ProjectScripts.FindByFileName(ProjectScripts.List(), Path.GetFileName(path))
                ?? (File.Exists(diskPath) ? path : null);
            if (existing != null)
            {
                _createError = $"{existing} already exists, so nothing was written. Copy the code instead, or move or delete that file.";
                return;
            }

            // A script in the Assets folder joins an assembly definition there, which has to reference the SDK.
            var assemblyDefinitions = Directory.GetFiles(Path.GetDirectoryName(diskPath)!, "*.asmdef");
            if (assemblyDefinitions.Length > 0 && !EditorUtility.DisplayDialog(
                    "Assembly definition in Assets",
                    $"{Path.GetFileName(assemblyDefinitions[0])} sits in your Assets folder, so the new script joins that assembly. It only compiles if the assembly references Immutable.Audience.Runtime. Create anyway?",
                    "Create anyway",
                    "Cancel"))
            {
                return;
            }

            if (_scan != null && _scan.FoundInit && !EditorUtility.DisplayDialog(
                    "Init already found",
                    "Your project already calls ImmutableAudience.Init. The SDK ignores a second call and logs a warning, so this script's settings would not apply. Create it anyway?",
                    "Create anyway",
                    "Cancel"))
            {
                return;
            }

            try
            {
                // CreateNew fails rather than overwrite, even if the file appeared since the check above.
                using (var stream = new FileStream(diskPath, FileMode.CreateNew, FileAccess.Write))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                {
                    writer.Write(script);
                }

                AssetDatabase.ImportAsset(path);
                _createdPath = path;
                EditorGUIUtility.PingObject(AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(path));
                _scanPending = true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                _createError = "Could not create the script: " + ex.Message;
            }
        }

        private void DrawCheckStep()
        {
            DrawHeading("5. Check your project");
            EditorGUILayout.LabelField(
                "Looks through the scripts in Assets and in your own packages for an Init call, and updates when your scripts change. It only reads them.",
                EditorStyles.wordWrappedMiniLabel);

            var hasScanError = !string.IsNullOrEmpty(_scanError);
            if (hasScanError)
                EditorGUILayout.HelpBox("Could not check the project: " + _scanError, MessageType.Error);

            if (_scanTask != null || (_scan == null && !hasScanError))
                EditorGUILayout.LabelField("Checking...", EditorStyles.miniLabel);

            if (GUILayout.Button("Check again", GUILayout.Width(100f))) StartScan();

            if (_scan == null) return;

            foreach (var line in _scan.Lines)
            {
                EditorGUILayout.HelpBox(
                    line.Text,
                    line.Severity == ScanSeverity.Warning ? MessageType.Warning : MessageType.Info);
            }
        }

        // A result belongs to the key and address it was sent with, so editing either clears it.
        private void ClearTestResult()
        {
            _answer = null;
            _pending = null;
        }

        private string ServerAddress()
        {
            return Constants.MessagesUrl(InstallWizardLogic.NormalizeServerUrl(_serverUrl));
        }

        private void SendTest()
        {
            var payload = InstallWizardLogic.BuildTestPayload(Guid.NewGuid().ToString(), DateTime.UtcNow);

            _answer = null;
            _pending = TestMessageClient.PostAsync(ServerAddress(), _key.Trim(), payload);
        }

        // A scan already running is followed by another, so the result always reflects the latest scripts.
        private void StartScan()
        {
            if (_scanTask != null)
            {
                _scanPending = true;
                return;
            }

            _scanError = null;
            try
            {
                _scanTask = ProjectScripts.ScanAsync();
            }
            catch (Exception ex)
            {
                _scan = null;
                _scanError = ex.Message;
            }
        }

        private void CollectScan()
        {
            if (_scanTask == null || !_scanTask.IsCompleted) return;

            if (_scanTask.IsFaulted)
            {
                _scan = null;
                _scanError = _scanTask.Exception?.GetBaseException().Message ?? "The scan failed.";
            }
            else
            {
                _scan = _scanTask.Result;
            }

            _scanTask = null;
            Repaint();
        }

        private static void DrawHeading(string text)
        {
            EditorGUILayout.Space();
            EditorGUILayout.LabelField(text, EditorStyles.boldLabel);
        }
    }
}
