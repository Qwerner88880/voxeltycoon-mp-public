using System;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using UnityEngine;
using UnityEngine.Networking;

namespace SimGame.Engine;

// Звуки без звука
[StandsFor("UnityEngine.AudioClip")]
public static class AudioClipStub
{
    public static AudioClip Construct_Internal()
    {
        var clip = (AudioClip)FormatterServices.GetUninitializedObject(typeof(AudioClip));
        Body.Attach(clip, new Body());
        return clip;
    }

    public static string GetName(AudioClip self) => Body.Of(self).Name;

    public static float get_length(AudioClip self) => 1f;

    public static int get_samples(AudioClip self) => 44100;

    public static int get_channels(AudioClip self) => 1;

    public static int get_frequency(AudioClip self) => 44100;
}

// Файлы с диска считаются прочитанными, а в сеть отсюда не уходит ничего: ни статистика игры, ни запросы к сайтам
[StandsFor("UnityEngine.Networking.UnityWebRequest")]
public static class WebRequestStub
{
    private static readonly ConditionalWeakTable<UnityWebRequest, string> Urls = new();

    public static UnityWebRequest.UnityWebRequestError SetUrl(UnityWebRequest self, string url)
    {
        Urls.Remove(self);
        Urls.Add(self, url ?? "");
        return UnityWebRequest.UnityWebRequestError.OK;
    }

    public static string GetUrl(UnityWebRequest self) => Urls.TryGetValue(self, out string url) ? url : "";

    public static bool get_isModifiable(UnityWebRequest self) => true;

    public static UnityWebRequest.Result get_result(UnityWebRequest self) =>
        GetUrl(self).StartsWith("file:", StringComparison.Ordinal) ? UnityWebRequest.Result.Success : UnityWebRequest.Result.ConnectionError;

    public static UnityWebRequestAsyncOperation BeginWebRequest(UnityWebRequest self) =>
        (UnityWebRequestAsyncOperation)Operations.Create(true, typeof(UnityWebRequestAsyncOperation));
}

[StandsFor("UnityEngine.Networking.DownloadHandlerAudioClip")]
public static class AudioFileStub
{
    public static AudioClip GetContent(UnityWebRequest www) => AudioClipStub.Construct_Internal();
}

// Картинка нужна только размером: он записан в начале файла PNG
[StandsFor("UnityEngine.ImageConversion")]
public static class ImageStub
{
    public static bool LoadImage(Texture2D tex, byte[] data, bool markNonReadable)
    {
        if (data == null || data.Length < 24 || data[1] != 'P') return false;
        int At(int i) => data[i] << 24 | data[i + 1] << 16 | data[i + 2] << 8 | data[i + 3];
        Body.Of(tex).Set("w", At(16));
        Body.Of(tex).Set("h", At(20));
        return true;
    }

    public static byte[] EncodeToPNG(Texture2D tex) => new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 0, 4, 0, 0, 0, 4 };
}

[StandsFor("UnityEngine.Audio.AudioMixer")]
public static class MixerStub
{
    private static UnityEngine.Audio.AudioMixerGroup _group;

    public static UnityEngine.Audio.AudioMixerGroup[] FindMatchingGroups(UnityEngine.Audio.AudioMixer self, string subPath)
    {
        if (!Body.Alive(_group))
        {
            _group = (UnityEngine.Audio.AudioMixerGroup)FormatterServices.GetUninitializedObject(typeof(UnityEngine.Audio.AudioMixerGroup));
            Body.Attach(_group, new Body { Name = "Master" });
        }
        return new[] { _group };
    }
}

// Движущиеся части построек не двигаются, но состояние анимации помнит, что в него записали
[StandsFor("UnityEngine.Animation")]
public static class AnimationStub
{
    private static readonly ConditionalWeakTable<Animation, System.Collections.Generic.Dictionary<string, AnimationState>> States = new();
    private static int _last;

    public static AnimationState GetState(Animation self, string name)
    {
        var mine = States.GetOrCreateValue(self);
        if (mine.TryGetValue(name, out var state)) return state;
        state = (AnimationState)FormatterServices.GetUninitializedObject(typeof(AnimationState));
        state.m_Ptr = (IntPtr)(++_last);
        return mine[name] = state;
    }
}

// Тексты лежат в resources.assets как есть: длина имени, имя, длина текста, текст
public static class Texts
{
    private static byte[] _file;

    public static TextAsset Make(string name)
    {
        // конструктор TextAsset компилятору net48 не виден: в нём новые типы
        var asset = (TextAsset)FormatterServices.GetUninitializedObject(typeof(TextAsset));
        Body.Attach(asset, new Body { Name = name }).Set("text", Read(name));
        return asset;
    }

    public static string Read(string name)
    {
        _file ??= System.IO.File.ReadAllBytes(Game.DataPath + "/resources.assets");
        byte[] key = System.Text.Encoding.UTF8.GetBytes(name);
        for (int i = 4; i < _file.Length - key.Length - 8; i++)
        {
            if (_file[i] != key[0] || BitConverter.ToInt32(_file, i - 4) != key.Length) continue;
            int j = 1;
            while (j < key.Length && _file[i + j] == key[j]) j++;
            if (j < key.Length) continue;
            int at = (i + key.Length + 3) & ~3;
            int length = BitConverter.ToInt32(_file, at);
            if (length > 0 && length < _file.Length - at - 4) return System.Text.Encoding.UTF8.GetString(_file, at + 4, length);
        }
        return "";
    }
}

[StandsFor("UnityEngine.TextAsset")]
public static class TextAssetStub
{
    public static void Internal_CreateInstance(TextAsset self, string text) => Body.Attach(self, new Body()).Set("text", text);

    public static byte[] get_bytes(TextAsset self) => System.Text.Encoding.UTF8.GetBytes(Body.Of(self).Get("text", ""));
}

// Задания игры выполняются сразу и по порядку, без потоков
[StandsFor("Unity.Jobs.IJobParallelForExtensions")]
public static class ParallelStub
{
    public static Unity.Jobs.JobHandle Schedule<T>(T jobData, int arrayLength, int innerloopBatchCount, Unity.Jobs.JobHandle dependsOn) where T : struct, Unity.Jobs.IJobParallelFor
    {
        Run(jobData, arrayLength);
        return default;
    }

    public static void Run<T>(T jobData, int arrayLength) where T : struct, Unity.Jobs.IJobParallelFor
    {
        for (int i = 0; i < arrayLength; i++) jobData.Execute(i);
    }
}

// Так игра только плавно двигает картинки грузов на конвейере; сам груз считается без этого
[StandsFor("UnityEngine.Jobs.IJobParallelForTransformExtensions")]
public static class ParallelTransformStub
{
    public static Unity.Jobs.JobHandle Schedule<T>(T jobData, UnityEngine.Jobs.TransformAccessArray transforms, Unity.Jobs.JobHandle dependsOn) where T : struct, UnityEngine.Jobs.IJobParallelForTransform => default;
}
