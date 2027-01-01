using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace SimGame;

// Общие часы сторон одного прогона: никто не уходит вперёд других больше чем на пару кадров.
// Файл — по 8 байтов на сторону: её время. Кто закончил, пишет бесконечность.
internal sealed class Meeting
{
    private const double Ahead = 0.07, Patience = 30;

    private readonly FileStream _file;
    private readonly int _slot;
    private readonly double _offset;
    private readonly byte[] _all;

    public Meeting(string file, int slot, double offset)
    {
        _slot = slot;
        _offset = offset;
        _file = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, 1);
        _all = new byte[_file.Length];
    }

    public void Wait(double mine)
    {
        mine += _offset;
        Write(mine);
        double before = double.NaN;
        var still = Stopwatch.StartNew();
        for (int i = 0; ; i++)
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
            if (i < 50) Thread.SpinWait(200);
            else Thread.Sleep(i < 200 ? 0 : 1);
        }
    }

    public void Leave() => Write(double.PositiveInfinity);

    private double Slowest()
    {
        _file.Position = 0;
        int read = _file.Read(_all, 0, _all.Length);
        double slowest = double.PositiveInfinity;
        for (int i = 0; i + 8 <= read; i += 8) if (i / 8 != _slot) slowest = Math.Min(slowest, BitConverter.ToDouble(_all, i));
        return slowest;
    }

    private void Write(double time)
    {
        _file.Position = _slot * 8;
        _file.Write(BitConverter.GetBytes(time), 0, 8);
        _file.Flush();
    }
}
