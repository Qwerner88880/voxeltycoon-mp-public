"""Кому из партий хватит места рядом. Память партии растёт: хост грузит мир, гость ждёт, потом грузит свой. Если держать под
каждую её наибольший размер всё время, половина разрешённой памяти пустует. Поэтому помним, сколько партия занимала на каждой
секунде прошлого прогона и какой был час её игры, и складываем эти кривые. По часам видно, где партия сейчас на самом деле.
Незнакомая до первого прогона считается по наибольшему размеру."""
import json
import os

# место держим с запасом: по времени — на случай, если дальше партия пойдёт быстрее или медленнее прежнего, и немного по размеру
DRIFT, SPARE = 1.1, 1.05


class Ahead:
    """Сколько гигабайт партия займёт через столько-то секунд. curve — по секундам: [гигабайты, час игры]."""

    def __init__(self, curve, weight):
        self.sizes = [size for size, _ in curve] if curve else []
        self.hours = []
        for _, hour in curve or []:
            # сторона, начатая заново, часы назад не переводит: час партии только растёт
            self.hours.append(max(hour, self.hours[-1] if self.hours else 0.0))
        self.peak = max(self.sizes) * SPARE if curve else weight
        # сколько партия, скорее всего, продлится; у незнакомой срока нет
        self.took = len(curve) if curve else None
        self.first = self.line(0)

    def moved(self, place, seconds, hour):
        """Где партия на прошлой кривой: прошло seconds секунд, на часах игры hour. Пока мир грузится, часы стоят — идём по времени."""
        if not self.took:
            return 0.0
        place += seconds
        since = next((i for i, h in enumerate(self.hours) if h >= hour), self.took - 1)
        until = next((i for i in range(since, self.took) if self.hours[i] > hour), self.took) if since < self.took else since
        return min(max(place, since - 1), until, self.took - 1)

    def line(self, place):
        """Гигабайты на каждой из следующих секунд, начиная с места place на прошлой кривой. None — срока нет."""
        if not self.took:
            return None
        line = []
        while True:
            early, late = place + len(line) / DRIFT - 1, place + len(line) * DRIFT + 1
            if early >= self.took:
                return line
            line.append(max(self.sizes[max(0, int(early)):int(late) + 1]) * SPARE)


class Room:
    """Общая память прогона: limit гигабайт на все партии вместе."""

    def __init__(self, limit):
        self.limit, self.live = limit, {}

    def enter(self, name, ahead):
        # место на кривой и во сколько раз партия сейчас больше, чем там
        self.live[name] = [ahead, 0.0, 1.0]

    def leave(self, name):
        del self.live[name]

    def seen(self, name, seconds, hour, size):
        """С прошлого раза прошло seconds секунд, на часах партии hour, занимает она size. Больше прежнего — ждём того же и дальше."""
        ahead, place, _ = self.live[name]
        place = ahead.moved(place, seconds, hour)
        self.live[name] = [ahead, place, max(1.0, size / (ahead.sizes[int(place)] * SPARE)) if ahead.took and ahead.sizes[int(place)] > 0.1 else 1.0]

    def load(self, seconds):
        """Сколько займут идущие партии на каждой из ближайших секунд."""
        load = [0.0] * seconds
        for ahead, place, more in self.live.values():
            for i, size in enumerate((ahead.line(place) or [ahead.peak] * seconds)[:seconds]):
                load[i] += size * more
        return load

    def fits(self, ahead, load):
        """Поместится ли ещё одна; load — ответ load(). Предел действует и на первую."""
        return all(taken + size <= self.limit for taken, size in zip(load, ahead.first or [ahead.peak] * len(load)))


class Curves:
    """Кривые прошлых прогонов: ключ партии — [гигабайты, час игры] на каждой секунде."""

    def __init__(self, path):
        self.path = path
        self.known = json.load(open(path, encoding="utf-8")) if os.path.exists(path) else {}

    def get(self, key):
        return self.known.get(key)

    def put(self, fresh):
        """Дописать измеренное. Файл подменяется целиком: прерванная запись его не испортит."""
        self.known.update(fresh)
        with open(self.path + ".new", "w", encoding="utf-8") as file:
            json.dump(self.known, file)
        os.replace(self.path + ".new", self.path)
