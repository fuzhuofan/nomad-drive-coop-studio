using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using Mirror;
using Newtonsoft.Json;
using NomadDrive.Features.Restoration;
using PaintCore;
using PaintIn3D;
using UnityEngine;

namespace NomadCoopTool
{
    public sealed class StudioCommand
    {
        public string id = "";
        public string action = ""; // wash | sand | polish | full_restore | base_paint | print_decal | toggle_preview | undo | export_palette
        public float size = 1.2f;
        public float angle = 0f;
        public float opacity = 1.0f;
        public float depth = 0.6f;
        public bool autoPrep = true;
        public string solidColorHex = "#FFFFFF";
    }

    public sealed class StudioResult
    {
        public string id = "";
        public bool ok;
        public string message = "";
        public string timestamp = "";
    }

    public sealed class PaletteExportItem
    {
        public string name;
        public string hex;
        public int r;
        public int g;
        public int b;
    }

    public sealed class CoopVehicleStudio : MonoBehaviour
    {
        private string _cmdDir;
        private string _cmdFile;
        private string _resultFile;
        private string _paletteFile;
        private string _printImageFile;

        private float _nextPollAt;
        private bool _paletteExported;
        private float _nextPaletteCheckAt;

        // Live 3D Itasha Preview State
        private bool _previewMode;
        private bool _poseLocked;
        private bool _flipX;
        private float _size = 1.4f;
        private float _angle = 0f;
        private float _opacity = 1.0f;
        private float _depth = 0.7f;
        private bool _autoPrep = true;

        // Current target hit pose (live raycast or locked)
        private bool _hasPose;
        private Vector3 _posePoint;
        private Vector3 _poseNormal;
        private Vector3 _poseUpRef;
        private RestorableVehicleSurface _poseSurface;

        // 10-step Undo Stack (stores PNG snapshots of affected surfaces before each stamp)
        private readonly List<UndoRecord> _undoStack = new List<UndoRecord>();
        private const int MaxUndoSteps = 10;

        // Delayed multiplayer texture sync queue
        private readonly List<PendingSync> _pendingSyncs = new List<PendingSync>();

        // Toast notification
        private string _toastText = "";
        private float _toastUntil;

        // Reusable PaintIn3D Decal + textures (normal & horizontally flipped)
        private CwPaintDecal _decal;
        private Texture2D _cachedArtTex;
        private Texture2D _cachedMaskTex;
        private Texture2D _cachedArtTexFlipped;
        private Texture2D _cachedMaskTexFlipped;
        private DateTime _cachedImageWriteUtc;

        private sealed class PendingSync
        {
            public RestorableVehicleSurface Surface;
            public int FramesLeft;
        }

        private sealed class SurfaceSnapshot
        {
            public RestorableVehicleSurface Surface;
            public byte[] ColorPng;
            public byte[] MaskPng;
        }

        private sealed class UndoRecord
        {
            public string Label;
            public List<SurfaceSnapshot> Snapshots = new List<SurfaceSnapshot>();
        }

        private void Awake()
        {
            _cmdDir = Path.Combine(CoopConfig.ToolRoot, "commands");
            _cmdFile = Path.Combine(_cmdDir, "cmd.json");
            _resultFile = Path.Combine(_cmdDir, "result.json");
            _paletteFile = Path.Combine(_cmdDir, "palette.json");
            _printImageFile = Path.Combine(_cmdDir, "print_image.png");

            try { Directory.CreateDirectory(_cmdDir); } catch { }
            CoopLogger.Info("CoopVehicleStudio initialized (3D Itasha Live Preview F9, Lock T, Flip F, Confirm Enter, Undo Backspace).");
        }

        private void OnDestroy()
        {
            ClearCachedTextures();
        }

        private void ClearCachedTextures()
        {
            if (_cachedArtTex != null) { Destroy(_cachedArtTex); _cachedArtTex = null; }
            if (_cachedMaskTex != null) { Destroy(_cachedMaskTex); _cachedMaskTex = null; }
            if (_cachedArtTexFlipped != null) { Destroy(_cachedArtTexFlipped); _cachedArtTexFlipped = null; }
            if (_cachedMaskTexFlipped != null) { Destroy(_cachedMaskTexFlipped); _cachedMaskTexFlipped = null; }
        }

        private void Update()
        {
            // 1. Flush delayed multiplayer texture syncs
            if (_pendingSyncs.Count > 0)
            {
                for (int i = _pendingSyncs.Count - 1; i >= 0; i--)
                {
                    _pendingSyncs[i].FramesLeft--;
                    if (_pendingSyncs[i].FramesLeft <= 0)
                    {
                        var surf = _pendingSyncs[i].Surface;
                        _pendingSyncs.RemoveAt(i);
                        try
                        {
                            if (surf != null && surf.NetworkSync != null)
                                surf.NetworkSync.SyncSurfaceTextures(surf.SurfaceId);
                        }
                        catch (Exception ex) { CoopLogger.Warn("SyncSurfaceTextures error: " + ex.Message); }
                    }
                }
            }

            // 2. Auto-export in-game SprayPaintPalette
            if (!_paletteExported && Time.unscaledTime >= _nextPaletteCheckAt)
            {
                _nextPaletteCheckAt = Time.unscaledTime + 3f;
                TryExportPalette();
            }

            // 3. Poll Web UI command file every 0.2s
            if (Time.unscaledTime >= _nextPollAt)
            {
                _nextPollAt = Time.unscaledTime + 0.2f;
                PollCommandFile();
            }

            // 4. Hotkey F9: Toggle 3D Live Itasha Preview Mode
            if (Input.GetKeyDown(KeyCode.F9))
            {
                TogglePreviewMode();
            }

            // 5. Hotkey Ctrl+Z or Backspace (outside preview or inside preview) to Undo last print
            bool ctrlHeld = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            if ((ctrlHeld && Input.GetKeyDown(KeyCode.Z)) || (_previewMode && Input.GetKeyDown(KeyCode.Backspace)))
            {
                if (NetworkServer.active && _undoStack.Count > 0)
                {
                    var uRes = RunUndo(new StudioResult { id = "hotkey_undo" });
                    WriteResult(uRes);
                    ShowToast(uRes.message);
                }
            }

            // 6. Drive 3D Live Preview Mode
            if (_previewMode)
            {
                UpdatePreviewMode();
            }
        }

        private void TogglePreviewMode(bool? forceState = null)
        {
            if (!NetworkServer.active)
            {
                ShowToast("仅主机（Host）进世界后可使用 3D 痛车涂装预览");
                _previewMode = false;
                return;
            }

            bool next = forceState.HasValue ? forceState.Value : !_previewMode;
            if (next)
            {
                if (!File.Exists(_printImageFile))
                {
                    ShowToast("请先在网页控制台「主机车库」上传图案，再按 F9 开启 3D 预览！");
                    _previewMode = false;
                    return;
                }
                if (!LoadPrintTextures(out string err))
                {
                    ShowToast("图案加载失败: " + err);
                    _previewMode = false;
                    return;
                }
                _previewMode = true;
                _poseLocked = false;
                ShowToast("已开启 3D 痛车实时预览！对准房车：滚轮缩放 | Q/E旋转 | F镜像 | T锁定走动观察 | Enter确认印上 | Backspace撤回");
            }
            else
            {
                _previewMode = false;
                _poseLocked = false;
                ShowToast("已退出 3D 痛车预览模式");
            }
        }

        private void UpdatePreviewMode()
        {
            if (!NetworkServer.active)
            {
                _previewMode = false;
                return;
            }

            if (Input.GetKeyDown(KeyCode.Escape))
            {
                _previewMode = false;
                _poseLocked = false;
                ShowToast("已退出 3D 痛车预览模式");
                return;
            }

            bool fine = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            float dt = Time.unscaledDeltaTime;

            // Scale: Mouse Wheel or [ / ]
            float wheel = Input.mouseScrollDelta.y;
            if (Mathf.Abs(wheel) > 0.01f)
            {
                _size = Mathf.Clamp(_size + wheel * (fine ? 0.03f : 0.12f), 0.2f, 5.0f);
            }
            if (Input.GetKey(KeyCode.LeftBracket))  _size = Mathf.Clamp(_size - (fine ? 0.3f : 1.0f) * dt, 0.2f, 5.0f);
            if (Input.GetKey(KeyCode.RightBracket)) _size = Mathf.Clamp(_size + (fine ? 0.3f : 1.0f) * dt, 0.2f, 5.0f);

            // Rotate: Q / E or , / .
            float rotSpeed = fine ? 15f : 65f;
            if (Input.GetKey(KeyCode.Q) || Input.GetKey(KeyCode.Comma))  _angle = WrapAngle(_angle + rotSpeed * dt);
            if (Input.GetKey(KeyCode.E) || Input.GetKey(KeyCode.Period)) _angle = WrapAngle(_angle - rotSpeed * dt);
            if (Input.GetKeyDown(KeyCode.R)) _angle = 0f; // reset angle

            // Flip X: F (for symmetric left/right side Itasha!)
            if (Input.GetKeyDown(KeyCode.F))
            {
                _flipX = !_flipX;
                ShowToast(_flipX ? "已切换为：左右镜像翻转" : "已恢复为：正向原图");
            }

            // Lock / Unlock position: T (so player can step back and inspect from all angles!)
            if (Input.GetKeyDown(KeyCode.T))
            {
                if (!_hasPose && !_poseLocked)
                {
                    ShowToast("请先把准星对准房车车身后再按 T 锁定位置！");
                }
                else
                {
                    _poseLocked = !_poseLocked;
                    ShowToast(_poseLocked
                        ? "🔒 位置已锁定！你现在可以退后绕车观察整体效果，用方向键 ↑↓←→ 精细平移，满意按 Enter 印上！"
                        : "🔓 已解锁位置，图案重新跟随准星移动");
                }
            }

            // Update pose from live raycast when unlocked, OR nudge along surface plane when locked
            Camera cam = Camera.main;
            if (!_poseLocked)
            {
                _hasPose = false;
                if (cam != null && Physics.Raycast(cam.transform.position, cam.transform.forward, out RaycastHit hit, 18f))
                {
                    var surf = hit.collider.GetComponentInParent<RestorableVehicleSurface>();
                    if (surf != null)
                    {
                        _hasPose = true;
                        _posePoint = hit.point;
                        _poseNormal = hit.normal;
                        _poseUpRef = Mathf.Abs(Vector3.Dot(hit.normal, Vector3.up)) > 0.92f ? cam.transform.up : Vector3.up;
                        _poseSurface = surf;
                    }
                }
            }
            else if (_hasPose)
            {
                // Nudge locked decal along the surface tangent plane with Arrow keys!
                Quaternion baseRot = Quaternion.LookRotation(-_poseNormal, _poseUpRef);
                Vector3 rightDir = baseRot * Vector3.right;
                Vector3 upDir = baseRot * Vector3.up;
                float moveSpeed = fine ? 0.12f : 0.45f;
                Vector3 delta = Vector3.zero;
                if (Input.GetKey(KeyCode.RightArrow)) delta += rightDir * (moveSpeed * dt);
                if (Input.GetKey(KeyCode.LeftArrow))  delta -= rightDir * (moveSpeed * dt);
                if (Input.GetKey(KeyCode.UpArrow))    delta += upDir * (moveSpeed * dt);
                if (Input.GetKey(KeyCode.DownArrow))  delta -= upDir * (moveSpeed * dt);

                if (delta.sqrMagnitude > 0f)
                {
                    Vector3 candidate = _posePoint + delta;
                    // Re-snap onto curved vehicle surface along normal
                    if (Physics.Raycast(candidate + _poseNormal * 0.5f, -_poseNormal, out RaycastHit snapHit, 1.5f))
                    {
                        var snapSurf = snapHit.collider.GetComponentInParent<RestorableVehicleSurface>();
                        if (snapSurf != null)
                        {
                            _posePoint = snapHit.point;
                            _poseNormal = snapHit.normal;
                            _poseSurface = snapSurf;
                        }
                        else
                        {
                            _posePoint = candidate;
                        }
                    }
                    else
                    {
                        _posePoint = candidate;
                    }
                }
            }

            // Render live non-destructive 3D PaintIn3D preview directly on the RV mesh!
            if (_hasPose && _poseSurface != null)
            {
                StampDecalAtPose(isPreview: true);
            }

            // Confirm permanent print: Enter / KeypadEnter / F10
            if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter) || Input.GetKeyDown(KeyCode.F10))
            {
                if (!_hasPose || _poseSurface == null)
                {
                    ShowToast("当前未对准房车车身！请对准车身看到 3D 预览后再按 Enter 确认打印。");
                }
                else
                {
                    var res = CommitStampAtPose(new StudioResult { id = "confirm_print" });
                    WriteResult(res);
                    ShowToast(res.message);
                    _poseLocked = false;
                }
            }
        }

        private void OnGUI()
        {
            if (Time.unscaledTime < _toastUntil && !string.IsNullOrEmpty(_toastText))
            {
                GUI.Box(new Rect(18, 18, 620, 36), "  🎨 " + _toastText);
            }

            if (_previewMode)
            {
                float w = 760f;
                float h = 76f;
                float x = (Screen.width - w) * 0.5f;
                float y = Screen.height - h - 22f;
                string lockTxt = _poseLocked ? "🔒已锁定(可用方向键↑↓←→微调)" : "🎯跟随准星";
                string flipTxt = _flipX ? "镜像" : "正向";
                string hitTxt = _hasPose && _poseSurface != null ? $"对准: {_poseSurface.name}" : "⚠请将准星对准房车车身";
                string line1 = $"[3D 痛车贴膜预览]  {lockTxt}  |  尺寸: {_size:F2}m  |  旋转: {_angle:F0}°  |  方向: {flipTxt}  |  可撤回: {_undoStack.Count}步  |  {hitTxt}";
                string line2 = "操作: [滚轮 / [ ]] 缩放   [Q / E] 旋转(R归零)   [F] 左右镜像   [T] 锁定位置退后看效果   [Enter] 确认打印   [Backspace] 撤回   [F9/Esc] 退出";
                GUI.Box(new Rect(x, y, w, h), line1 + "\n\n" + line2);
            }
        }

        private void ShowToast(string msg)
        {
            _toastText = msg;
            _toastUntil = Time.unscaledTime + 4.5f;
            CoopLogger.Info("[VehicleStudio] " + msg);
        }

        private static float WrapAngle(float a)
        {
            while (a > 180f) a -= 360f;
            while (a < -180f) a += 360f;
            return a;
        }

        private void PollCommandFile()
        {
            if (!File.Exists(_cmdFile)) return;
            try
            {
                string json = Encoding.UTF8.GetString(File.ReadAllBytes(_cmdFile)).TrimStart('\uFEFF');
                try { File.Delete(_cmdFile); } catch { }
                if (string.IsNullOrWhiteSpace(json)) return;

                var cmd = JsonConvert.DeserializeObject<StudioCommand>(json);
                if (cmd == null) return;

                var res = ExecuteCommand(cmd);
                WriteResult(res);
                ShowToast(res.message);
            }
            catch (Exception ex) { CoopLogger.Warn("PollCommandFile error: " + ex.Message); }
        }

        private void WriteResult(StudioResult res)
        {
            try
            {
                res.timestamp = DateTime.Now.ToString("HH:mm:ss");
                File.WriteAllBytes(_resultFile, Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(res, Formatting.Indented)));
            }
            catch { }
        }

        private StudioResult ExecuteCommand(StudioCommand cmd)
        {
            var res = new StudioResult { id = cmd.id ?? "" };

            if (cmd.action == "export_palette")
            {
                int n = TryExportPalette(force: true);
                res.ok = true;
                res.message = $"已导出游戏内置喷漆色板（共 {n} 种色彩）。";
                return res;
            }

            if (!NetworkServer.active)
            {
                res.ok = false;
                res.message = "仅主机（Host）进世界后可使用车库修车与 3D 痛车涂装功能。";
                return res;
            }

            switch ((cmd.action ?? "").ToLowerInvariant())
            {
                case "wash":
                    return RunVehicleCare(res, "一键清洗", s => s.ClearDirt(true));
                case "sand":
                    return RunVehicleCare(res, "一键打磨除锈", s => s.ClearRust(true));
                case "polish":
                    return RunVehicleCare(res, "一键抛光", s => s.ApplyFullPolish(true));
                case "full_restore":
                    return RunVehicleCare(res, "一键全车精修（洗+打磨+补漆+抛光）", s => s.PristineFinish(true));
                case "base_paint":
                    return RunBasePaint(res, cmd.solidColorHex);
                case "undo":
                    return RunUndo(res);
                case "toggle_preview":
                    _size = Mathf.Clamp(cmd.size, 0.2f, 5.0f);
                    _angle = cmd.angle;
                    _opacity = Mathf.Clamp01(cmd.opacity);
                    _depth = Mathf.Clamp(cmd.depth, 0.15f, 2.0f);
                    _autoPrep = cmd.autoPrep;
                    ClearCachedTextures(); // force reload fresh uploaded image
                    TogglePreviewMode(true);
                    res.ok = _previewMode;
                    res.message = _previewMode
                        ? "✓ 已开启游戏内 3D 痛车贴膜实时预览！切回游戏对准房车调整大小/角度/位置，满意按 Enter 印上，印歪按 Backspace 撤回！"
                        : "开启 3D 预览失败，请检查图案是否上传成功。";
                    return res;
                case "print_decal":
                    _size = Mathf.Clamp(cmd.size, 0.2f, 5.0f);
                    _angle = cmd.angle;
                    _opacity = Mathf.Clamp01(cmd.opacity);
                    _depth = Mathf.Clamp(cmd.depth, 0.15f, 2.0f);
                    _autoPrep = cmd.autoPrep;
                    ClearCachedTextures();
                    if (!_hasPose || !_poseLocked)
                    {
                        Camera cam = Camera.main;
                        if (cam != null && Physics.Raycast(cam.transform.position, cam.transform.forward, out RaycastHit hit, 18f))
                        {
                            var surf = hit.collider.GetComponentInParent<RestorableVehicleSurface>();
                            if (surf != null)
                            {
                                _hasPose = true;
                                _posePoint = hit.point;
                                _poseNormal = hit.normal;
                                _poseUpRef = Mathf.Abs(Vector3.Dot(hit.normal, Vector3.up)) > 0.92f ? cam.transform.up : Vector3.up;
                                _poseSurface = surf;
                            }
                        }
                    }
                    return CommitStampAtPose(res);
                default:
                    res.ok = false;
                    res.message = "未知指令: " + cmd.action;
                    return res;
            }
        }

        // ------------------------------------------------------------------ Stamp & Undo

        private void StampDecalAtPose(bool isPreview)
        {
            if (!LoadPrintTextures(out _)) return;
            EnsureDecalComponent();

            Texture2D art = _flipX ? _cachedArtTexFlipped : _cachedArtTex;
            Texture2D mask = _flipX ? _cachedMaskTexFlipped : _cachedMaskTex;
            if (art == null || mask == null) return;

            Quaternion rot = Quaternion.LookRotation(-_poseNormal, _poseUpRef) * Quaternion.Euler(0f, 0f, _angle);
            float aspect = art.height > 0 ? (float)art.width / art.height : 1f;
            Vector3 scale = new Vector3(_size * aspect, _size, _depth);

            _decal.Layers = -1;
            _decal.TargetModel = null;
            _decal.TargetTexture = null;
            _decal.Scale = scale;
            _decal.Radius = 0.5f;
            _decal.Hardness = 100f;
            // IMPORTANT: In PaintIn3D, NormalFront is the front-face opacity multiplier (must be 1.0f for 100% vivid color!)
            _decal.NormalFront = 1.0f;
            _decal.NormalBack = 0.0f;
            _decal.NormalFade = 0.05f;
            _decal.Angle = 0f;
            _decal.Shape = null;

            // Pass 1: Paint Mask (matches PaintSprayCore.MaskSphere: Additive on Red channel!)
            _decal.Group = new CwGroup(_poseSurface.PaintMaskGroupIndex);
            _decal.BlendMode = CwBlendMode.Additive(new Vector4(1f, 0f, 0f, 0f));
            _decal.Texture = mask;
            _decal.Color = Color.white;
            _decal.Opacity = 1.0f;
            _decal.HandleHitPoint(isPreview, 0, 1f, 0, _posePoint, rot);

            // Pass 2: Paint Color (100% full-strength AlphaBlend onto PaintColor texture)
            _decal.Group = new CwGroup(_poseSurface.PaintColorGroupIndex);
            _decal.BlendMode = CwBlendMode.AlphaBlend(Vector4.one);
            _decal.Texture = art;
            _decal.Color = Color.white;
            _decal.Opacity = _opacity;
            _decal.HandleHitPoint(isPreview, 0, 1f, 0, _posePoint, rot);
        }

        private StudioResult CommitStampAtPose(StudioResult res)
        {
            if (!_hasPose || _poseSurface == null)
            {
                res.ok = false;
                res.message = "未对准房车车身！请先按 F9 开启 3D 预览并对准房车车身。";
                return res;
            }
            if (!LoadPrintTextures(out string err))
            {
                res.ok = false;
                res.message = "读取图案失败: " + err;
                return res;
            }

            try
            {
                var vehicleRoot = FindVehicleRoot(_poseSurface.transform);
                var vehicleSurfaces = vehicleRoot.GetComponentsInChildren<RestorableVehicleSurface>(true);
                float aspect = _cachedArtTex.height > 0 ? (float)_cachedArtTex.width / _cachedArtTex.height : 1f;
                float radius = _size * Mathf.Max(1f, aspect) + 1.5f;
                float radiusSqr = radius * radius;

                var affected = new List<RestorableVehicleSurface>();
                foreach (var s in vehicleSurfaces)
                {
                    if (s == null) continue;
                    if (s == _poseSurface || Vector3.SqrMagnitude(s.transform.position - _posePoint) <= radiusSqr)
                        affected.Add(s);
                }

                // 1) Save Undo snapshot BEFORE stamping so user can always Backspace / Ctrl+Z!
                PushUndoSnapshot("图案打印", affected);

                // 2) Optional auto-prep
                if (_autoPrep)
                {
                    _poseSurface.ClearDirt(true);
                    _poseSurface.ClearRust(true);
                }

                // 3) Commit permanent decal onto RV mesh
                StampDecalAtPose(isPreview: false);

                // 4) Sync updated textures to multiplayer clients
                foreach (var s in affected) QueueTextureSync(s);

                res.ok = true;
                res.message = $"✓ 痛车图案已印到「{_poseSurface.name}」（尺寸 {_size:F2}m，已同步好友 | 不满意按 Backspace 秒撤回，剩余可撤回 {_undoStack.Count} 步）";
                return res;
            }
            catch (Exception ex)
            {
                CoopLogger.Error("CommitStampAtPose error: " + ex);
                res.ok = false;
                res.message = "打印图案异常: " + ex.Message;
                return res;
            }
        }

        private void PushUndoSnapshot(string label, List<RestorableVehicleSurface> surfaces)
        {
            try
            {
                var rec = new UndoRecord { Label = label };
                foreach (var s in surfaces)
                {
                    if (s == null) continue;
                    var snap = new SurfaceSnapshot { Surface = s };
                    if (s.PaintColorTexture != null) snap.ColorPng = s.PaintColorTexture.GetPngData(true);
                    if (s.PaintMaskTexture != null)  snap.MaskPng  = s.PaintMaskTexture.GetPngData(true);
                    rec.Snapshots.Add(snap);
                }
                if (rec.Snapshots.Count > 0)
                {
                    _undoStack.Add(rec);
                    while (_undoStack.Count > MaxUndoSteps) _undoStack.RemoveAt(0);
                }
            }
            catch (Exception ex)
            {
                CoopLogger.Warn("PushUndoSnapshot warning: " + ex.Message);
            }
        }

        private StudioResult RunUndo(StudioResult res)
        {
            if (_undoStack.Count == 0)
            {
                res.ok = false;
                res.message = "没有可撤回的打印记录。";
                return res;
            }

            var rec = _undoStack[_undoStack.Count - 1];
            _undoStack.RemoveAt(_undoStack.Count - 1);

            int restored = 0;
            foreach (var snap in rec.Snapshots)
            {
                if (snap.Surface == null) continue;
                try
                {
                    if (snap.ColorPng != null && snap.Surface.PaintColorTexture != null)
                        snap.Surface.PaintColorTexture.LoadFromData(snap.ColorPng, true);
                    if (snap.MaskPng != null && snap.Surface.PaintMaskTexture != null)
                        snap.Surface.PaintMaskTexture.LoadFromData(snap.MaskPng, true);
                    QueueTextureSync(snap.Surface);
                    restored++;
                }
                catch (Exception ex) { CoopLogger.Warn("Undo restore error: " + ex.Message); }
            }

            res.ok = restored > 0;
            res.message = $"↩ 已撤回上一步「{rec.Label}」（恢复 {restored} 块车身贴图并同步好友，剩余可撤回 {_undoStack.Count} 步）";
            return res;
        }

        // ------------------------------------------------------------------ Vehicle Care

        private StudioResult RunVehicleCare(StudioResult res, string label, Action<RestorableVehicleSurface> op)
        {
            var surfaces = FindTargetVehicleSurfaces(out string vehicleName);
            if (surfaces.Count == 0)
            {
                res.ok = false;
                res.message = "附近未找到可修复的车辆（请靠近你的房车或将准星对准车身）。";
                return res;
            }

            int done = 0;
            foreach (var s in surfaces)
            {
                try { op(s); done++; }
                catch (Exception ex) { CoopLogger.Warn($"{label} surface {s.name} error: {ex.Message}"); }
            }

            res.ok = done > 0;
            res.message = $"✓ {label}完成！已处理「{vehicleName}」共 {done} 块车身表面，并已同步给联机好友。";
            return res;
        }

        private StudioResult RunBasePaint(StudioResult res, string hex)
        {
            if (!ColorUtility.TryParseHtmlString(string.IsNullOrEmpty(hex) ? "#FFFFFF" : hex, out Color col))
                col = Color.white;

            var surfaces = FindTargetVehicleSurfaces(out string vehicleName);
            if (surfaces.Count == 0)
            {
                res.ok = false;
                res.message = "附近未找到可喷漆的车辆。";
                return res;
            }

            PushUndoSnapshot("全车底色", surfaces);

            int done = 0;
            var clearM = typeof(RestorableVehicleSurface).GetMethod("ClearAndNotify",
                BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            foreach (var s in surfaces)
            {
                try
                {
                    s.ClearDirt(true);
                    s.ClearRust(true);
                    s.ApplyFullPaint(true);
                    if (s.PaintColorTexture != null)
                    {
                        if (clearM != null) clearM.Invoke(s, new object[] { s.PaintColorTexture, col });
                        else s.PaintColorTexture.Clear(null, col);
                        QueueTextureSync(s);
                    }
                    done++;
                }
                catch (Exception ex) { CoopLogger.Warn($"BasePaint {s.name} error: {ex.Message}"); }
            }

            res.ok = done > 0;
            res.message = $"✓ 一键全车喷底色 ({hex}) 完成！已处理「{vehicleName}」共 {done} 块表面并同步好友（可撤回）。";
            return res;
        }

        private List<RestorableVehicleSurface> FindTargetVehicleSurfaces(out string vehicleName)
        {
            vehicleName = "车辆";
            var result = new List<RestorableVehicleSurface>();
            Camera cam = Camera.main;

            Transform targetRoot = null;
            if (cam != null && Physics.Raycast(cam.transform.position, cam.transform.forward, out RaycastHit hit, 20f))
            {
                var surf = hit.collider.GetComponentInParent<RestorableVehicleSurface>();
                if (surf != null) targetRoot = FindVehicleRoot(surf.transform);
            }

            var allSurfaces = UnityEngine.Object.FindObjectsByType<RestorableVehicleSurface>(FindObjectsSortMode.None);
            if (targetRoot == null && allSurfaces != null && allSurfaces.Length > 0)
            {
                Vector3 refPos = cam != null ? cam.transform.position : Vector3.zero;
                float bestDist = float.MaxValue;
                RestorableVehicleSurface best = null;
                foreach (var s in allSurfaces)
                {
                    if (s == null) continue;
                    float d = Vector3.SqrMagnitude(s.transform.position - refPos);
                    if (d < bestDist) { bestDist = d; best = s; }
                }
                if (best != null && bestDist <= 40f * 40f) targetRoot = FindVehicleRoot(best.transform);
            }

            if (targetRoot == null) return result;
            vehicleName = targetRoot.name;
            var childSurfs = targetRoot.GetComponentsInChildren<RestorableVehicleSurface>(true);
            if (childSurfs != null) result.AddRange(childSurfs);
            return result;
        }

        private static Transform FindVehicleRoot(Transform t)
        {
            Transform cur = t;
            while (cur != null)
            {
                if (cur.GetComponent<RestorationNetworkSync>() != null) return cur;
                cur = cur.parent;
            }
            return t.root;
        }

        private void EnsureDecalComponent()
        {
            if (_decal != null) return;
            var go = new GameObject("NomadCoop_DecalPrinter");
            DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            _decal = go.AddComponent<CwPaintDecal>();
        }

        private bool LoadPrintTextures(out string err)
        {
            err = "";
            try
            {
                if (!File.Exists(_printImageFile)) { err = "未找到 print_image.png"; return false; }
                DateTime wt = File.GetLastWriteTimeUtc(_printImageFile);
                if (_cachedArtTex != null && _cachedMaskTex != null && wt == _cachedImageWriteUtc) return true;

                byte[] png = File.ReadAllBytes(_printImageFile);
                var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                if (!ImageConversion.LoadImage(tex, png)) { Destroy(tex); err = "PNG 解码失败"; return false; }
                tex.wrapMode = TextureWrapMode.Clamp;
                tex.filterMode = FilterMode.Bilinear;

                int w = tex.width, h = tex.height;
                Color32[] src = tex.GetPixels32();
                Color32[] mask = new Color32[src.Length];
                Color32[] flipArt = new Color32[src.Length];
                Color32[] flipMask = new Color32[src.Length];

                for (int y = 0; y < h; y++)
                {
                    int row = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        Color32 c = src[row + x];
                        Color32 m = new Color32(255, 255, 255, c.a);
                        mask[row + x] = m;
                        int fx = (w - 1 - x);
                        flipArt[row + fx] = c;
                        flipMask[row + fx] = m;
                    }
                }

                var mTex = MakeTex(w, h, mask);
                var fArt = MakeTex(w, h, flipArt);
                var fMask = MakeTex(w, h, flipMask);

                ClearCachedTextures();
                _cachedArtTex = tex;
                _cachedMaskTex = mTex;
                _cachedArtTexFlipped = fArt;
                _cachedMaskTexFlipped = fMask;
                _cachedImageWriteUtc = wt;
                return true;
            }
            catch (Exception ex) { err = ex.Message; return false; }
        }

        private static Texture2D MakeTex(int w, int h, Color32[] pixels)
        {
            var t = new Texture2D(w, h, TextureFormat.RGBA32, false);
            t.SetPixels32(pixels);
            t.Apply(false, false);
            t.wrapMode = TextureWrapMode.Clamp;
            t.filterMode = FilterMode.Bilinear;
            return t;
        }

        private void QueueTextureSync(RestorableVehicleSurface surf)
        {
            if (surf == null) return;
            foreach (var p in _pendingSyncs)
            {
                if (p.Surface == surf) { p.FramesLeft = 3; return; }
            }
            _pendingSyncs.Add(new PendingSync { Surface = surf, FramesLeft = 3 });
        }

        private int TryExportPalette(bool force = false)
        {
            try
            {
                var palettes = Resources.FindObjectsOfTypeAll<SprayPaintPalette>();
                if ((palettes == null || palettes.Length == 0) && !force) return 0;

                var list = new List<PaletteExportItem>();
                var seen = new HashSet<string>();
                if (palettes != null)
                {
                    foreach (var pal in palettes)
                    {
                        if (pal == null) continue;
                        for (int i = 0; i < pal.Count; i++)
                        {
                            if (pal.TryGet(i, out var entry) && entry != null)
                            {
                                Color32 c32 = entry.Color;
                                string hex = $"#{c32.r:X2}{c32.g:X2}{c32.b:X2}";
                                if (seen.Add(hex))
                                {
                                    list.Add(new PaletteExportItem
                                    {
                                        name = string.IsNullOrEmpty(entry.ColorName) ? hex : entry.ColorName,
                                        hex = hex,
                                        r = c32.r,
                                        g = c32.g,
                                        b = c32.b
                                    });
                                }
                            }
                        }
                    }
                }
                if (list.Count > 0)
                {
                    File.WriteAllBytes(_paletteFile, Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(list, Formatting.Indented)));
                    _paletteExported = true;
                    CoopLogger.Info($"Exported {list.Count} in-game SprayPaintPalette colors to {_paletteFile}");
                }
                return list.Count;
            }
            catch (Exception ex) { CoopLogger.Warn("TryExportPalette error: " + ex.Message); return 0; }
        }
    }
}
