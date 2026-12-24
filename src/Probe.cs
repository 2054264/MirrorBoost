using System;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MirrorBoost;

/// <summary>
/// 崩溃探针：把主线程活动写入独立文件（append + 立即落盘），
/// 跨游戏启动保留，用来定位 0xc0000005 崩溃前 MirrorBoost 最后执行到哪。
/// 纯写入，无副作用。
/// </summary>
internal static class Probe
{
    private static readonly object Sync = new object();
    private static StreamWriter _writer;
    private static bool _initFailed;
    private static string _lastScene = "";
    private static float _nextTick;
    private static int _tickCount;

    internal static string FilePath => Path.Combine(Plugin.ModDirectory ?? ".", "crash_probe.log");

    internal static void Mark(string tag)
    {
        try
        {
            lock (Sync)
            {
                if (_writer == null)
                {
                    if (_initFailed) return;
                    try
                    {
                        string path = FilePath;
                        Directory.CreateDirectory(Path.GetDirectoryName(path));
                        var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                        _writer = new StreamWriter(fs, new UTF8Encoding(false)) { AutoFlush = true };
                        _writer.WriteLine("===== session start " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " =====");
                    }
                    catch
                    {
                        _initFailed = true;
                        return;
                    }
                }

                if (_writer == null) return;
                _writer.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + "  " + tag);
            }
        }
        catch { }
    }

    /// <summary>每帧调用（内部限频），记录场景名变化与心跳</summary>
    internal static void Tick()
    {
        try
        {
            string scene;
            try { scene = SceneManager.GetActiveScene().name; }
            catch { scene = "?"; }

            if (scene != _lastScene)
            {
                _lastScene = scene;
                Mark("scene -> " + scene);
                _nextTick = 0f;
                return;
            }

            float now = Time.realtimeSinceStartup;
            if (now < _nextTick) return;
            _nextTick = now + 1f;
            _tickCount++;
            Mark("tick #" + _tickCount + " scene=" + scene);
        }
        catch { }
    }
}
