"""Сколько компьютера брать. Пока за ним кто-то есть — только малые ядра (или половина, если все одинаковые) и половину памяти:
игре и браузеру остаются все быстрые ядра. Никого нет — всё. Меняется и посреди прогона: сел за компьютер — симулятор потеснится."""
import ctypes
import os
import struct
import time

# сколько гигабайт и партий рядом
QUIET, FULL = (5, 8), (10, 20)
# столько секунд никто не трогал мышь и клавиатуру — значит, ушли
AWAY = 300
NT = os.name == "nt"


class LastInput(ctypes.Structure):
    _fields_ = [("size", ctypes.c_uint32), ("tick", ctypes.c_uint32)]


def somebody():
    """Есть ли кто за компьютером: недавно трогали мышь или клавиатуру, или что-то идёт на весь экран (игра с геймпадом, кино)."""
    if not NT:
        return False
    last, screen = LastInput(8, 0), ctypes.c_int(0)
    ctypes.windll.user32.GetLastInputInfo(ctypes.byref(last))
    ctypes.windll.shell32.SHQueryUserNotificationState(ctypes.byref(screen))
    return ((ctypes.windll.kernel32.GetTickCount() - last.tick) & 0xFFFFFFFF) / 1000 < AWAY or screen.value in (2, 3, 4)


def small_cores():
    """Маска медленных ядер; у процессора с одинаковыми — половина потоков."""
    size = ctypes.c_uint32(0)
    ctypes.windll.kernel32.GetLogicalProcessorInformationEx(0, None, ctypes.byref(size))
    data, at, kinds = (ctypes.c_ubyte * size.value)(), 0, {}
    ctypes.windll.kernel32.GetLogicalProcessorInformationEx(0, data, ctypes.byref(size))
    data = bytes(data)
    while at < len(data):
        # запись о ядре: вид, длина, признаки, класс (у быстрых больше), …, маска потоков
        length, kind, mask = struct.unpack_from("<I", data, at + 4)[0], data[at + 9], struct.unpack_from("<Q", data, at + 32)[0]
        kinds[kind] = kinds.get(kind, 0) | mask
        at += length
    if len(kinds) > 1:
        return kinds[min(kinds)]
    count = os.cpu_count() or 2
    return ((1 << count) - 1) & ~((1 << (count + 1) // 2) - 1) or 1


def affinity(handle, mask):
    ctypes.windll.kernel32.SetProcessAffinityMask(ctypes.c_void_p(handle), ctypes.c_size_t(mask))


class Manners:
    def __init__(self, load="auto", memory=None, jobs=0, say=print):
        self.load, self.memory, self.jobs, self.say = load, memory, jobs, say
        self.quiet, self.asked = None, 0.0

    def settle(self, sides=()):
        """Посмотреть, есть ли кто рядом, и занять столько, сколько можно. Ответ: гигабайты и партии рядом."""
        now = time.time()
        if self.quiet is None or self.load == "auto" and now - self.asked > 5:
            self.asked = now
            quiet = self.load == "quiet" or self.load == "auto" and somebody()
            if quiet != self.quiet:
                self.quiet = quiet
                if NT:
                    mask = small_cores() if quiet else (1 << (os.cpu_count() or 1)) - 1
                    # новые процессы перенимают ядра у нас, идущим ставим сами
                    affinity(-1, mask)
                    for side in sides:
                        affinity(int(side._handle), mask)
                self.say("нагрузка: %s, до %g ГБ и %d партий рядом" % (("тихая, только малые ядра" if NT else "тихая") if quiet else "полная", *self.room()))
        return self.room()

    def room(self):
        memory, jobs = QUIET if self.quiet else FULL
        # на компьютере послабее партий рядом меньше
        return self.memory or memory, self.jobs or max(1, min(jobs, (os.cpu_count() or 4) * (3 if self.quiet else 5) // (10 if self.quiet else 7)))
