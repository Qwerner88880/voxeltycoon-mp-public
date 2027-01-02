using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace SimGame;

// Общие часы сторон одного прогона: никто не уходит вперёд других больше чем на пару кадров.
// Файл — по 8 байтов на сторону: её время. Кто закончил, пишет бесконечность. Стороны видят его как общую память:
// запись через поток файла стоила дороже самого кадра. За временем там же лежит, до какого часа сторона ждёт остальных:
// дошедший до него будит её событием Windows. Раньше ждущий крутился вхолостую и отнимал процессор у других партий.
internal sealed class Meeting
{
    private const double Ahead = 0.07, Patience = 30;

    [DllImport("kernel32", SetLastError = true)] private static extern IntPtr CreateFileMapping(SafeFileHandle file, IntPtr security, uint protect, uint high, uint low, string name);
    [DllImport("kernel32", SetLastError = true)] private static extern IntPtr MapViewOfFile(IntPtr mapping, uint access, uint high, uint low, UIntPtr size);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] private static extern IntPtr CreateEventW(IntPtr security, bool manual, bool set, string name);
    [DllImport("kernel32")] private static extern bool SetEvent(IntPtr handle);
    [DllImport("kernel32")] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("winmm")] private static extern uint timeBeginPeriod(uint milliseconds);

    private readonly FileStream _file;
    private readonly IntPtr _shared;
    private readonly int _slots;
    private readonly int _slot;
    private readonly double _offset;
    private readonly IntPtr[] _bells;

    // сколько простояла эта сторона: всего и во время самой игры, когда все уже вошли
    public double Waited;
    public int Waits;

    public Meeting(string file, int slot, double offset)
    {
        timeBeginPeriod(1);
        _slot = slot;
        _offset = offset;
        _file = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, 1);
        _slots = (int)_file.Length / 16;
        _shared = MapViewOfFile(CreateFileMapping(_file.SafeFileHandle, IntPtr.Zero, 4, 0, 0, null), 6, 0, 0, UIntPtr.Zero);
        if (_shared == IntPtr.Zero) throw new IOException("can not share " + file + ", error " + Marshal.GetLastWin32Error());
        _bells = new IntPtr[_slots];
        // имя события — из полного пути: у каждого прогона своя папка
        string name = "simgame-" + Path.GetFullPath(file).ToLowerInvariant().Replace('\\', '/') + "-";
        for (int i = 0; i < _slots; i++)
        {
            _bells[i] = CreateEventW(IntPtr.Zero, false, false, name + i);
            if (_bells[i] == IntPtr.Zero) throw new IOException("can not create the bell of " + file + ", error " + Marshal.GetLastWin32Error());
        }
    }

    public void Wait(double mine)
    {
        mine += _offset;
        Write(mine);
        if (Slowest() >= mine - Ahead) return;
        double before = double.NaN;
        var still = Stopwatch.StartNew();
        var waited = Stopwatch.StartNew();
        // сначала просьба разбудить, потом проверка: иначе сосед мог дойти между ними и не позвонить
        Interlocked.Exchange(ref At(_slots + _slot), BitConverter.DoubleToInt64Bits(mine - Ahead));
        while (true)
        {
            double slowest = Slowest();
            if (slowest >= mine - Ahead) break;
            if (slowest != before)
            {
                before = slowest;
                still.Restart();
            }
            // другая сторона занята внутри кадра, а может, ждёт нас по сети: стоять вечно нельзя
            else if (still.Elapsed.TotalSeconds > Patience)
            {
                Console.WriteLine($"gave up waiting at {mine:0.00}: the slowest side stands at {slowest:0.00}");
                break;
            }
            // время упавшей или остановленной стороны пишет stand.py, он не звонит: поэтому и со сроком
            WaitForSingleObject(_bells[_slot], 20);
        }
        Interlocked.Exchange(ref At(_slots + _slot), BitConverter.DoubleToInt64Bits(double.PositiveInfinity));
        Waited += waited.Elapsed.TotalSeconds;
        Waits++;
        // долгое ожидание — либо загрузка соседа, либо ошибка стенда: пусть будет видно в out*.txt
        if (waited.Elapsed.TotalSeconds > 3) Console.WriteLine($"waited {waited.Elapsed.TotalSeconds:0.0} s at {mine:0.00}");
    }

    public bool Alone => double.IsPositiveInfinity(Slowest());

    public void Leave() => Write(double.PositiveInfinity);

    private unsafe ref long At(int place) => ref *((long*)_shared + place);

    private double Read(int place) => BitConverter.Int64BitsToDouble(Interlocked.Read(ref At(place)));

    private double Slowest()
    {
        double slowest = double.PositiveInfinity;
        for (int i = 0; i < _slots; i++) if (i != _slot) slowest = Math.Min(slowest, Read(i));
        return slowest;
    }

    private void Write(double time)
    {
        Interlocked.Exchange(ref At(_slot), BitConverter.DoubleToInt64Bits(time));
        for (int i = 0; i < _slots; i++) if (i != _slot && time >= Read(_slots + i)) SetEvent(_bells[i]);
    }
}
