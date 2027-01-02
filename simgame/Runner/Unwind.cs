using System;
using System.Runtime.InteropServices;

// Mono записывает каждый собранный метод в таблицу Windows, нужную лишь отладчику и разбору падений: два обращения к системе на метод,
// а методов у стороны полтора десятка тысяч. Если функции этой таблицы в системе нет, Mono сам отдаёт сведения только по запросу.
// Поэтому на время запуска среды отвечаем ей, что функции нет.
internal static unsafe class Unwind
{
    [DllImport("kernel32")] private static extern bool VirtualProtect(IntPtr address, nint size, uint access, out uint before);

    private static delegate* unmanaged<IntPtr, IntPtr, IntPtr> _real;

    [UnmanagedCallersOnly]
    private static IntPtr Ask(IntPtr module, IntPtr name) =>
        (ulong)name > 0xFFFF && Marshal.PtrToStringAnsi(name) is "RtlAddGrowableFunctionTable" or "RtlGrowFunctionTable" or "RtlDeleteGrowableFunctionTable" ? IntPtr.Zero : _real(module, name);

    // Подменяет GetProcAddress в таблице импорта библиотеки module. Ответ — адрес ячейки или ноль, если её нет
    public static IntPtr* Hide(IntPtr module)
    {
        byte* at = (byte*)module;
        byte* head = at + *(int*)(at + 0x3C);
        // каталог импорта — второй в списке; список в 64-битном заголовке начинается с 0x88
        int imports = *(int*)(head + 0x90);
        for (int* library = (int*)(at + imports); library[3] != 0; library += 5)
        {
            var names = (long*)(at + library[0]);
            var cells = (IntPtr*)(at + library[4]);
            for (; *names != 0; names++, cells++)
            {
                if (*names < 0 || Marshal.PtrToStringAnsi((IntPtr)(at + *names + 2)) != "GetProcAddress") continue;
                _real = (delegate* unmanaged<IntPtr, IntPtr, IntPtr>)*cells;
                Put(cells, (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, IntPtr>)&Ask);
                return cells;
            }
        }
        return null;
    }

    public static void Restore(IntPtr* cell)
    {
        if (cell != null) Put(cell, (IntPtr)_real);
    }

    private static void Put(IntPtr* cell, IntPtr value)
    {
        VirtualProtect((IntPtr)cell, sizeof(IntPtr), 4, out uint before);
        *cell = value;
        VirtualProtect((IntPtr)cell, sizeof(IntPtr), before, out _);
    }
}
