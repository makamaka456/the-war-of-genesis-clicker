namespace DuelDx;

/// <summary>
/// 그림 · 소리 저장소의 메모리 한도 — 원본은 한 번 읽은 것을 끝까지 쥐어 오래 할수록 메모리가 는다(PC 는 괜찮지만 폰은 안드로이드가 게임을 꺼 버린다).
/// 한도를 넘으면 오래 안 쓴 것부터 버린다. 방금 쓴 것(<see cref="KeepMs"/>)과 붙들어 둔 것은 넘어도 둔다. 버린 것은 다음에 쓸 때 원본이 파일에서 다시 읽는다.
/// </summary>
/// <remarks>잠금은 부르는 쪽 몫이다 — 그 저장소를 지키는 잠금 안에서 부른다.</remarks>
internal sealed class MemoryCap<T>(long limit, Func<T, long> size)
{
    private readonly Dictionary<int, long> _used = [];

    /// <summary>방금 썼다고 적는다.</summary>
    internal void Touch(int key) => _used[key] = Environment.TickCount64;

    /// <summary>새로 넣은 뒤 부른다 — 넘쳤으면 한도의 3/4 까지 줄인다.</summary>
    internal void Trim(Dictionary<int, T> store, Func<int, bool>? pinned = null)
    {
        long cap = limit * MemoryCap.Percent / 100, sum = store.Values.Sum(size);
        if (sum <= cap) return;
        long old = Environment.TickCount64 - MemoryCap.KeepMs;
        foreach (int key in store.Keys.Where(k => _used.GetValueOrDefault(k) < old && pinned?.Invoke(k) != true)
                                      .OrderBy(k => _used.GetValueOrDefault(k)).ToList())
        {
            if (sum <= cap * 3 / 4) break;
            if (size(store[key]) is var bytes && bytes == 0) continue;   // 「없는 그림」 표시는 둔다
            sum -= bytes;
            store.Remove(key);
            _used.Remove(key);
        }
    }
}

internal static class MemoryCap
{
    /// <summary>이 시간 안에 쓴 것은 한도를 넘어도 안 버린다. 시험기가 줄여 본다.</summary>
    internal static long KeepMs = 60_000;

    /// <summary>한도에 곱하는 백분율 — 시험기가 줄여 본다.</summary>
    internal static long Percent = 100;

    internal static long Bytes(IEnumerable<SpriteFrame> frames)
    {
        long sum = 0;
        foreach (var f in frames) sum += 4L * f.Px.Length;
        return sum;
    }
}
