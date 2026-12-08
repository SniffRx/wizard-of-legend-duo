using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using BepInEx;
using HarmonyLib;
using UnityEngine;

[BepInPlugin("aaa.wol.release-proof", "Private Release proof", "1.0.0")]
public sealed class ReleaseProbe : BaseUnityPlugin
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private bool _finished;
    private long _lastLog;
    private void Awake()
    {
        Application.runInBackground = true;
        string saves = Path.Combine(Paths.GameRootPath, "autotest-saves-release-" + DateTime.UtcNow.Ticks);
        Directory.CreateDirectory(saves);
        AccessTools.Field(typeof(GameDataManager), "basePathStr").SetValue(null, saves + Path.DirectorySeparatorChar);
        Logger.LogInfo("[RELEASE-PROOF] Saves isolated in " + saves);
    }
    private void Update()
    {
        if (_finished) return;
        if (_clock.ElapsedMilliseconds - _lastLog >= 2000)
        {
            _lastLog = _clock.ElapsedMilliseconds;
            Logger.LogInfo("[RELEASE-PROOF] tick scene=" + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name);
        }
        var type = AccessTools.TypeByName("WolMultiplayer.Devices.AssignedInput");
        if (type != null && UnityEngine.Object.FindObjectOfType<TitleScreen>() != null && _clock.ElapsedMilliseconds > 5000)
        {
            object raw = AccessTools.Field(type, "_raw").GetValue(null);
            if (raw != null && AccessTools.Field(raw.GetType(), "_client").GetValue(raw) != null)
            {
                string error = (string)AccessTools.Field(raw.GetType(), "Error").GetValue(raw);
                if (!string.IsNullOrEmpty(error)) { Finish(false, error); return; }
                Finish(true, "Release plugin reached TitleScreen; external keyboard helper authenticated; isolated saves");
                return;
            }
        }
        if (_clock.ElapsedMilliseconds > 30000) Finish(false, "Release startup did not reach ready state");
    }
    private void Finish(bool pass, string detail)
    {
        _finished = true;
        // A synchronous result survives shutdown even if the buffered BepInEx log is truncated.
        File.WriteAllText(Path.Combine(Paths.GameRootPath, "release-proof.result"), (pass ? "PASS " : "FAIL ") + detail);
        Logger.LogInfo("[RELEASE-PROOF] " + (pass ? "PASS " : "FAIL ") + detail);
        Application.Quit();
    }
}
