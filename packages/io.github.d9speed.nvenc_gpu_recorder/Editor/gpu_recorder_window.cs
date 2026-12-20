using System;
using System.IO;
using System.Threading.Tasks;
using D9speed.Recording;
using D9speed.Recording.Editor;
using UnityEditor;
using UnityEngine;

namespace D9speed.NvencGpu.Editor
{
    public sealed class gpu_recorder_window : EditorWindow
    {
        enum capture_mode { manual, single_frame_png, seconds, frames }
        enum recording_source { game_view, camera_or_texture }
        const string key = "d9_nvenc_gpu_";
        const string window_title = "FFmpeg Recorder";
        [SerializeField] Camera camera_source;
        [SerializeField] RenderTexture texture_source;
        [SerializeField] gpu_recorder_options options = new gpu_recorder_options();
        [SerializeField] string output_directory, status = "", last_movie, last_ffmpeg, alpha_ffmpeg_path;
        [SerializeField] bool offline, with_alpha, export_png, last_premultiplied;
        [SerializeField] bool png_alpha = true;
        [SerializeField] bool prefer_vulkan = true;
        [SerializeField] capture_mode mode;
        [SerializeField] recording_source input;
        [SerializeField] float duration_seconds = 5f;
        [SerializeField] int duration_frames = 300;
        gpu_camera_recorder recorder;
        AlphaCaptureRecorder alpha_recorder;
        single_frame_png_capture png_capture;
        int recording_max_frames;
        Vector2Int recording_size;
        bool game_view => input == recording_source.game_view;
        Task<prepared_prores> preparation;
        Task<string> png_task;
        Vector2 scroll;
        readonly capture_range_preview preview = new capture_range_preview();
        (int source, int width, int height, bool png, bool alpha) preview_settings;
        string preview_error;
        bool recording => recorder != null && recorder.is_recording || alpha_recorder != null && alpha_recorder.IsRecording;
        bool finishing => png_task != null && !png_task.IsCompleted || recorder != null && !recorder.mux_task.IsCompleted;
        bool busy => recording || png_capture != null || preparation != null || finishing;
        string current_ffmpeg { get => with_alpha ? alpha_ffmpeg_path : options.ffmpeg_path; set { if (with_alpha) alpha_ffmpeg_path = value; else options.ffmpeg_path = value; } }

        [MenuItem("D9speed/Recorder/FFmpeg Recorder")]
        public static void open() => GetWindow<gpu_recorder_window>(window_title);
        void OnEnable()
        {
            titleContent = new GUIContent(window_title);
            minSize = new Vector2(390, 570);
            options.ffmpeg_path = EditorPrefs.GetString(key+"ffmpeg", "");
            if (string.IsNullOrWhiteSpace(options.ffmpeg_path)) options.ffmpeg_path = FfmpegEnvProbe.FindOnPath() ?? "";
            alpha_ffmpeg_path = EditorPrefs.GetString(key+"alpha_ffmpeg", EditorPrefs.GetString("D9speed.Recorder.FfmpegPath", ""));
            if (string.IsNullOrWhiteSpace(alpha_ffmpeg_path)) alpha_ffmpeg_path = FfmpegEnvProbe.FindOnPath() ?? options.ffmpeg_path;
            output_directory = EditorPrefs.GetString(key+"output", Path.GetFullPath("Recordings/nvenc_gpu"));
            AssemblyReloadEvents.beforeAssemblyReload += stop;
            EditorApplication.playModeStateChanged += on_play_state;
            EditorApplication.quitting += stop;
        }
        void OnDisable()
        {
            EditorApplication.delayCall -= take_preview;
            preview.Dispose();
            stop(); prores_encoding.finish_exports();
            AssemblyReloadEvents.beforeAssemblyReload -= stop;
            EditorApplication.playModeStateChanged -= on_play_state;
            EditorApplication.quitting -= stop;
        }
        void on_play_state(PlayModeStateChange value)
        {
            if (value != PlayModeStateChange.ExitingPlayMode) return;
            preview.Dispose();
            preview_error = null;
            stop();
        }
        void Update()
        {
            if (preview.waiting)
            {
                try { preview.poll(); }
                catch (Exception e) { preview.Dispose(); preview_error = e.Message; }
                if (!preview.waiting) Repaint();
            }
            if (preparation != null && preparation.IsCompleted)
            {
                var ready = preparation; preparation = null;
                try { var prepared = ready.GetAwaiter().GetResult(); if (EditorApplication.isPlaying) begin_alpha(prepared); }
                catch (Exception e) { fail(e); }
                Repaint();
            }
            if (png_task != null && png_task.IsCompleted)
            {
                try { status = "MOV・PNGの保存完了: " + png_task.GetAwaiter().GetResult(); }
                catch (Exception e) { fail(e); }
                png_task = null;
                Repaint();
            }
            if (recorder != null && recorder.session != null && !recorder.is_recording)
            {
                if (recorder.mux_task.IsFaulted) status = recorder.mux_task.Exception.GetBaseException().Message;
                else if (recorder.mux_task.IsCompleted)
                    status = string.IsNullOrEmpty(recorder.last_error) ? "MP4保存完了: " + recorder.options.output_path : recorder.last_error;
            }
            if (busy) Repaint();
        }
        void OnGUI()
        {
            scroll = EditorGUILayout.BeginScrollView(scroll);
            EditorGUILayout.LabelField(window_title, EditorStyles.boldLabel);
            using (new EditorGUI.DisabledScope(busy))
                mode = (capture_mode)EditorGUILayout.Popup("録画モード", (int)mode,
                    new[] { "手動停止", "シングルフレーム(png)", "指定秒数", "指定フレーム数" });
            if (mode == capture_mode.single_frame_png)
                EditorGUILayout.HelpBox("Playモードの次の描画フレームをPNGで保存します。FFmpegは不要です。", MessageType.Info);
            else
            {
                using (new EditorGUI.DisabledScope(busy))
                    with_alpha = EditorGUILayout.Popup("出力形式", with_alpha ? 1 : 0,
                        new[] { "HEVC / MP4（アルファなし）", game_view ? "ProRes 4444 / MOV" : "ProRes 4444 / MOV（アルファ付き）" }) == 1;
                EditorGUILayout.HelpBox(with_alpha
                    ? "ProRes 4444でMOVに保存します。Vulkanが使えない場合はCPUへ切り替えます。音声なし。"
                    : "NVIDIA / D3D11専用。画像をGPU内でNVENCへ渡し、停止後にMP4へ格納します。アルファなし・音声なし。", MessageType.Info);
            }
            EditorGUILayout.LabelField(SystemInfo.graphicsDeviceName);
            bool size_ready = true;
            using (new EditorGUI.DisabledScope(busy))
            {
                EditorGUI.BeginChangeCheck();
                input = (recording_source)EditorGUILayout.Popup("録画元", (int)input, new[] { "Game View", "カメラ / RenderTexture" });
                if (EditorGUI.EndChangeCheck()) { preview.Dispose(); preview_error = null; }
                if (game_view)
                {
                    string resolution = "Playモードで自動取得";
                    if (EditorApplication.isPlaying)
                    {
                        var size = busy ? recording_size : game_view_size(out _);
                        size_ready = valid_game_view_size(size);
                        resolution = size_ready ? $"{size.x} × {size.y} px" : "Game Viewの描画サイズを確認してください";
                    }
                    EditorGUILayout.LabelField("出力解像度", resolution);
                    EditorGUILayout.HelpBox("Game Viewに表示されたゲーム画面全体を、UIも含めて保存します。", MessageType.None);
                }
                else
                {
                    texture_source = (RenderTexture)EditorGUILayout.ObjectField("描画済み RenderTexture", texture_source, typeof(RenderTexture), false);
                    if (texture_source == null) camera_source = (Camera)EditorGUILayout.ObjectField("カメラ (Built-in)", camera_source, typeof(Camera), true);
                    options.width = EditorGUILayout.IntField("出力幅 (px)", options.width);
                    options.height = EditorGUILayout.IntField("出力高さ (px)", options.height);
                    using (new EditorGUI.DisabledScope(!EditorApplication.isPlaying))
                        if (GUILayout.Button("出力解像度をGame Viewに合わせる")) match_game_view_size();
                }
                if (mode == capture_mode.single_frame_png)
                {
                    if (!game_view) png_alpha = EditorGUILayout.Toggle("透過背景", png_alpha);
                }
                else
                {
                    options.fps = EditorGUILayout.IntField("FPS", options.fps);
                    if (mode == capture_mode.seconds) duration_seconds = EditorGUILayout.FloatField("録画秒数", duration_seconds);
                    if (mode == capture_mode.frames) duration_frames = EditorGUILayout.IntField("録画フレーム数", duration_frames);
                    if (with_alpha)
                    {
                        prefer_vulkan = EditorGUILayout.Toggle("Vulkanを優先", prefer_vulkan);
                        export_png = EditorGUILayout.Toggle(game_view ? "停止後にPNG連番も出力" : "停止後に透過PNG連番も出力", export_png);
                    }
                    else
                    {
                        options.bitrate = Mathf.Max(0, EditorGUILayout.IntField("目標ビットレート (bps)", options.bitrate));
                        options.cq = EditorGUILayout.IntSlider("CQ (0: ビットレート優先)", options.cq, 0, 51);
                    }
                }
                options.flip_vertical = EditorGUILayout.Toggle("上下反転", options.flip_vertical);
                if (mode != capture_mode.single_frame_png)
                {
                    offline = EditorGUILayout.Toggle("ゲーム時間をFPS固定", offline);
                    current_ffmpeg = EditorGUILayout.TextField("ffmpeg.exe", current_ffmpeg);
                }
                output_directory = EditorGUILayout.TextField("出力フォルダー", output_directory);
            }
            if (!game_view) draw_preview();
            if (!EditorApplication.isPlaying) EditorGUILayout.HelpBox("Playモードで録画を開始してください。", MessageType.None);
            if (mode == capture_mode.seconds) EditorGUILayout.HelpBox("録画秒数 × FPSのフレーム数で自動停止します。", MessageType.None);
            if (!game_view && mode != capture_mode.single_frame_png && with_alpha) EditorGUILayout.HelpBox("ProResは大容量です。VulkanのMOVはプリマルチプライド、CPUはストレートアルファ。PNG出力時にストレートへ変換します。", MessageType.None);
            using (new EditorGUI.DisabledScope(!EditorApplication.isPlaying || busy || !size_ready))
                if (GUILayout.Button(mode == capture_mode.single_frame_png ? "PNGを保存" : "録画開始")) EditorApplication.delayCall += start;
            if (mode != capture_mode.single_frame_png)
                using (new EditorGUI.DisabledScope(!recording))
                    if (GUILayout.Button(with_alpha ? "停止してMOVを保存" : "停止してMP4を保存")) EditorApplication.delayCall += stop;
            if (alpha_recorder != null)
            {
                EditorGUILayout.LabelField("フレーム", $"送信 {alpha_recorder.FramesPushed} / ドロップ {alpha_recorder.FramesDropped}");
                EditorGUILayout.LabelField("待機中", $"読戻し {alpha_recorder.PendingReadbacks} / 送信 {alpha_recorder.QueuedFrames}");
                EditorGUILayout.LabelField("生画像CPU読み戻し", $"{alpha_recorder.RawReadbackBytes / 1048576.0:F1} MiB");
            }
            else if (recorder != null && recorder.session != null)
            {
                var stats = recorder.session.stats;
                EditorGUILayout.LabelField("フレーム", $"取得 {stats.captured} / 圧縮 {stats.encoded} / 保存 {stats.written}");
                EditorGUILayout.LabelField("GPUバッファ待機", stats.backpressure.ToString());
                EditorGUILayout.LabelField("生画像CPU読み戻し", $"{stats.raw_readback_bytes} bytes");
            }
            if (!string.IsNullOrEmpty(status)) EditorGUILayout.HelpBox(status, MessageType.None);
            using (new EditorGUI.DisabledScope(busy || string.IsNullOrEmpty(last_movie) || !File.Exists(last_movie)))
                if (GUILayout.Button("直前のMOVからPNG連番を出力")) begin_png();
            if (GUILayout.Button("出力フォルダーを開く"))
            {
                try { Directory.CreateDirectory(output_directory); EditorUtility.RevealInFinder(output_directory); }
                catch (Exception e) { fail(e); }
            }
            EditorGUILayout.EndScrollView();
        }
        void OnInspectorUpdate()
        {
            if (game_view && EditorApplication.isPlaying && !busy) Repaint();
        }
        void start()
        {
            if (this == null || busy || !EditorApplication.isPlaying) return;
            preview.Dispose();
            try
            {
                if (gpu_recorder_session.active_sessions != 0 || AlphaCaptureRecorder.ActiveSessions != 0)
                    throw new InvalidOperationException("他の録画を停止してから開始してください。");
                if (!game_view && texture_source == null && source_camera == null)
                    throw new ArgumentException("カメラまたはRenderTextureを指定してください。");
                recording_size = game_view ? game_view_size(out _) : new Vector2Int(options.width, options.height);
                int width = recording_size.x, height = recording_size.y;
                if (mode == capture_mode.single_frame_png)
                {
                    if (width < 1 || height < 1) throw new ArgumentException("PNGの幅・高さは1以上にしてください。");
                    clear_recorders();
                    png_capture = create_recorder<single_frame_png_capture>();
                    png_capture.target_camera = source_camera; png_capture.source_texture = texture_source;
                    png_capture.capture_game_view = game_view;
                    png_capture.width = width; png_capture.height = height;
                    png_capture.alpha = !game_view && png_alpha; png_capture.flip_vertical = options.flip_vertical;
                    png_capture.output_path = make_output("frame_", ".png");
                    png_capture.finished += on_png_finished;
                    png_capture.begin(); status = "次の描画フレームをPNGに保存中…";
                    Repaint();
                    return;
                }
                if (width < 16 || height < 16 || width % 2 != 0 || height % 2 != 0 || options.fps < 1 || options.fps > 240)
                    throw new ArgumentException("幅・高さは16以上の偶数、FPSは1～240を指定してください。");
                recording_max_frames = frame_limit();
                if (!File.Exists(current_ffmpeg)) throw new FileNotFoundException("ffmpeg.exeを指定してください。");
                clear_recorders();
                EditorPrefs.SetString(key+"ffmpeg", options.ffmpeg_path);
                EditorPrefs.SetString(key+"alpha_ffmpeg", alpha_ffmpeg_path);
                EditorPrefs.SetString(key+"output", output_directory);
                if (with_alpha)
                {
                    string exe = current_ffmpeg;
                    bool vulkan = prefer_vulkan;
                    status = "ProResの動作を確認しています…";
                    preparation = Task.Run(() => prepare_alpha(exe, width, height, vulkan));
                }
                else
                {
                    recorder = create_recorder<gpu_camera_recorder>();
                    recorder.target_camera = source_camera; recorder.source_texture = texture_source;
                    recorder.capture_game_view = game_view;
                    recorder.options = JsonUtility.FromJson<gpu_recorder_options>(JsonUtility.ToJson(options));
                    recorder.options.width = width; recorder.options.height = height;
                    recorder.options.output_path = make_output("gpu_", ".mp4");
                    recorder.offline_mode = offline; recorder.max_frames = recording_max_frames;
                    recorder.begin(); status = "録画中: HEVC / GPU直接入力";
                }
            }
            catch (Exception e) { clear_recorders(); fail(e); }
            Repaint();
        }
        public static prepared_prores prepare_alpha(string exe, int width, int height, bool prefer_gpu)
        {
            var probe = FfmpegEnvProbe.Run(exe, false, prefer_gpu);
            if (!probe.Found) throw new FileNotFoundException(probe.error);
            bool vulkan = false; string reason = probe.error;
            if (prefer_gpu && probe.vulkan_prores_ok)
                vulkan = FfmpegEnvProbe.PreflightVulkanProres(probe.resolved_path, width, height, out reason);
            if (!vulkan && !probe.has_prores_ks) throw new NotSupportedException("使用できるProResエンコーダーがありません。 " + reason);
            return new prepared_prores { executable = probe.resolved_path, vulkan = vulkan,
                note = vulkan ? "Vulkan" : prefer_gpu ? "CPU（Vulkanを利用できないため切り替え） " + reason : "CPU（指定）" };
        }
        public sealed class prepared_prores { public string executable, note; public bool vulkan; }
        Camera source_camera => camera_source != null ? camera_source : Camera.main;

        (int source, int width, int height, bool png, bool alpha) current_preview_settings()
        {
            UnityEngine.Object source = texture_source != null ? (UnityEngine.Object)texture_source : source_camera;
            bool png = mode == capture_mode.single_frame_png;
            return (source != null ? source.GetInstanceID() : 0, options.width, options.height, png, png ? png_alpha : with_alpha);
        }

        void draw_preview()
        {
            var settings = current_preview_settings();
            if (!settings.Equals(preview_settings))
            {
                preview.Dispose();
                preview_error = null;
                preview_settings = settings;
            }
            EditorGUILayout.LabelField("録画範囲プレビュー", EditorStyles.boldLabel);
            var camera = source_camera;
            string input = texture_source != null ? $"RenderTexture「{texture_source.name}」全体"
                : camera != null ? $"カメラ「{camera.name}」" + (camera_source == null ? "（自動）" : "")
                : "カメラまたはRenderTextureを指定してください。";
            EditorGUILayout.LabelField("録画元", input);
            if (settings.width > 0 && settings.height > 0)
                EditorGUILayout.LabelField("出力", $"{settings.width} × {settings.height} px");
            using (new EditorGUI.DisabledScope(busy || preview.waiting || !EditorApplication.isPlaying || settings.source == 0))
                if (GUILayout.Button(preview.image == null ? "プレビューを取得" : "プレビューを更新"))
                    EditorApplication.delayCall += take_preview;
            if (preview.waiting) EditorGUILayout.LabelField("カメラの次の描画を待っています…");
            if (!string.IsNullOrEmpty(preview_error)) EditorGUILayout.HelpBox(preview_error, MessageType.Warning);
            if (preview.image == null) return;
            Rect area = GUILayoutUtility.GetRect(1, 156, GUILayout.ExpandWidth(true));
            if (Event.current.type != EventType.Repaint) return;
            EditorGUI.DrawRect(area, new Color(.12f, .12f, .12f));
            float scale = Mathf.Min((area.width - 4) / settings.width, (area.height - 4) / settings.height);
            Vector2 size = new Vector2(settings.width, settings.height) * scale;
            Rect frame = new Rect(area.center - size / 2, size);
            EditorGUI.DrawRect(new Rect(frame.x - 1, frame.y - 1, frame.width + 2, frame.height + 2), Color.gray);
            EditorGUI.DrawRect(frame, Color.black);
            GUI.DrawTextureWithTexCoords(frame, preview.image, preview.image_uv(options.flip_vertical), settings.alpha);
        }

        void take_preview()
        {
            if (this == null || game_view || !EditorApplication.isPlaying || busy) return;
            preview_settings = current_preview_settings();
            preview_error = null;
            try { preview.capture(source_camera, texture_source, options.width, options.height, preview_settings.png, preview_settings.alpha); }
            catch (Exception e) { preview.Dispose(); preview_error = e.Message; }
            Repaint();
        }
        string make_output(string prefix, string suffix) => Path.Combine(Path.GetFullPath(output_directory), prefix + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + suffix);
        static T create_recorder<T>() where T : Component => new GameObject("d9_capture") { hideFlags = HideFlags.DontSave }.AddComponent<T>();
        int frame_limit()
        {
            if (mode == capture_mode.manual) return 0;
            if (mode == capture_mode.frames)
            {
                if (duration_frames < 1) throw new ArgumentException("録画フレーム数は1以上にしてください。");
                return duration_frames;
            }
            if (float.IsNaN(duration_seconds) || float.IsInfinity(duration_seconds) || duration_seconds <= 0)
                throw new ArgumentException("録画秒数は0より大きくしてください。");
            double frames = Math.Ceiling((double)duration_seconds * options.fps);
            if (frames > int.MaxValue) throw new ArgumentException("録画秒数が長すぎます。");
            return Math.Max(1, (int)frames);
        }
        Vector2Int game_view_size(out bool rounded)
        {
            // Screen.width/height can refer to this recorder window inside OnGUI.
            PlayModeWindow.GetRenderingResolution(out uint width, out uint height);
            var pixels = new Vector2Int((int)width, (int)height);
            var size = mode == capture_mode.single_frame_png ? pixels
                : new Vector2Int(pixels.x & ~1, pixels.y & ~1);
            rounded = size != pixels;
            return size;
        }
        bool valid_game_view_size(Vector2Int size)
        {
            int minimum = mode == capture_mode.single_frame_png ? 1 : 16;
            return size.x >= minimum && size.y >= minimum;
        }
        void match_game_view_size()
        {
            var size = game_view_size(out bool rounded);
            if (!valid_game_view_size(size)) { status = "Game Viewのサイズが録画可能な範囲より小さいです。"; return; }
            int width = size.x, height = size.y;
            options.width = width; options.height = height;
            status = !rounded
                ? $"キャプチャサイズをGame Viewに合わせました: {width}×{height}"
                : $"Game Viewのサイズを録画可能な偶数へ調整しました: {width}×{height}";
        }
        void on_png_finished(string path, Exception error)
        {
            png_capture = null;
            status = error == null ? "PNG保存完了: " + path : "PNG保存に失敗しました: " + error.Message;
            Repaint();
        }
        void begin_alpha(prepared_prores prepared)
        {
            try
            {
                last_movie = make_output("alpha_", ".mov"); last_ffmpeg = prepared.executable; last_premultiplied = prepared.vulkan;
                alpha_recorder = create_recorder<AlphaCaptureRecorder>();
                alpha_recorder.Finished += on_alpha_finished;
                alpha_recorder.StartRecording(new AlphaCaptureRecorder.Config {
                    capture_game_view = game_view, target_camera = source_camera, source_texture = texture_source,
                    width = recording_size.x, height = recording_size.y,
                    fps = options.fps, max_frames = recording_max_frames, alpha = true, offline_mode = offline,
                    force_ldr = true, flip_vertical = options.flip_vertical, max_queue = 8
                }, prepared.executable, prores_encoding.arguments(recording_size.x, recording_size.y, options.fps, prepared.vulkan, last_movie, game_view), last_movie);
                status = "録画中: ProRes 4444 / " + prepared.note;
            }
            catch (Exception e) { clear_recorders(); fail(e); }
            Repaint();
        }
        void on_alpha_finished(int code, string path, string stderr)
        {
            status = code == 0 ? "MOV保存完了: " + path : "ProRes録画に失敗しました: " + stderr;
            if (code == 0 && export_png && alpha_recorder.FramesPushed > 0) begin_png();
            Repaint();
        }
        void begin_png()
        {
            try { png_task = prores_encoding.export_png(last_ffmpeg, last_movie, last_premultiplied); status = "MOV保存済み。透過PNG連番を出力中…"; }
            catch (Exception e) { fail(e); }
        }
        void stop()
        {
            preparation = null;
            try
            {
                if (png_capture != null)
                {
                    png_capture.finished -= on_png_finished;
                    png_capture.StopAllCoroutines();
                    Destroy(png_capture.gameObject);
                    png_capture = null;
                }
                if (recorder != null && recorder.is_recording) { recorder.stop(); status = "MP4に格納中: " + recorder.options.output_path; }
                if (alpha_recorder != null && alpha_recorder.IsRecording) alpha_recorder.StopRecording();
            }
            catch (Exception e) { fail(e); }
            Repaint();
        }
        void clear_recorders()
        {
            stop();
            if (recorder != null) DestroyImmediate(recorder.gameObject);
            if (alpha_recorder != null) { alpha_recorder.Finished -= on_alpha_finished; DestroyImmediate(alpha_recorder.gameObject); }
            recorder = null; alpha_recorder = null;
        }
        void fail(Exception e) { status = e.GetBaseException().Message; Debug.LogError("[GPU / Alpha Recorder] " + status); Repaint(); }
    }
}
