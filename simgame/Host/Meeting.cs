using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace SimGame;

// Общие часы сторон одного прогона: никто не уходит вперёд других больше чем на пару кадров.
// Файл — по 8 байтов на сторону: её время. Кто закончил, пишет бесконечность. Стороны видят его как общую память:
// запись через поток файла стоила дороже самого кадра.
internal sealed class Meeting
{
    // Spin — сколько миллисекунд ждать, не засыпая: кадр короче, а дольше — только жечь процессор, нужный другим партиям
    private const double Ahead = 0.07, Patience = 30, Spin = 0.3;

    [DllImport("kernel32", SetLastError = true)] private static extern IntPtr CreateFileMapping(SafeFileHandle file, IntPtr security, uint protect, uint high, uint low, string name);
    [DllImport("kernel32", SetLastError = true)] private static extern IntPtr MapViewOfFile(IntPtr mapping, uint access, uint high, uint low, UIntPtr size);

    [DllImport("winmm")] private static extern uint timeBeginPeriod(uint milliseconds);

    private readonly FileStream _file;
    private readonly IntPtr _shared;
    private readonly int _slots;
    private readonly int _slot;
    private readonly double _offset;

    public Meeting(string file, int slot, double offset)
    {
        timeBeginPeriod(1);
        _slot = slot;
        _offset = offset;
        _file = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, 1);
        _slots = (int)_file.Length / 8;
        _shared = MapViewOfFile(CreateFileMapping(_file.SafeFileHandle, IntPtr.Zero, 4, 0, 0, null), 6, 0, 0, UIntPtr.Zero);
        if (_shared == IntPtr.Zero) throw new IOException("can not share " + file + ", error " + Marshal.GetLastWin32Error());
    }

    public void Wait(double mine)
    {
        mine += _offset;
        Write(mine);
        double before = double.NaN;
        var still = Stopwatch.StartNew();
        var waited = Stopwatch.StartNew();
        while (true)
        {
            double slowest = Slowest();
            if (slowest >= mine - Ahead) return;
            if (slowest != before)
            {
                before = slowest;
                still.Restart();
            }
            // другая сторона занята внутри кадра, а может, ждёт нас по сети: стоять вечно нельзя
            else if (still.Elapsed.TotalSeconds > Patience) return;
            // Sleep(1) без timeBeginPeriod спит до 30 мс: уснул один, за ним другой, и так всю партию по очереди
            if (waited.Elapsed.TotalMilliseconds < Spin) Thread.SpinWait(300);
            else Thread.Sleep(1);
        }
    }

    public bool Alone => double.IsPositiveInfinity(Slowest());

    public void Leave() => Write(double.PositiveInfinity);

    private unsafe ref long At(int slot) => ref *((long*)_shared + slot);

    private double Slowest()
    {
        double slowest = double.PositiveInfinity;
        for (int i = 0; i < _slots; i++) if (i != _slot) slowest = Math.Min(slowest, BitConverter.Int64BitsToDouble(Interlocked.Read(ref At(i))));
        return slowest;
    }

    private void Write(double time)
    {
        Interlocked.Exchange(ref At(_slot), BitConverter.DoubleToInt64Bits(time));
    }
}
