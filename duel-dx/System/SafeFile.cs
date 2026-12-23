using System.IO;
using System.Text;

namespace DuelDx;

/// <summary>
/// 세이브 · 설정을 <b>깨지지 않게</b> 적는다 — 옆 파일(<c>.tmp</c>)에 다 적고 디스크까지 내린 뒤 이름을 바꿔 끼운다.
/// </summary>
/// <remarks>
/// <see cref="File.WriteAllText(string, string)"/> 는 있던 파일을 먼저 비우고 적는다 — 그 사이에 앱이 꺼지면(최근 앱에서 밀기 · 전원 · 메모리 부족)
/// 앞서 있던 멀쩡한 세이브까지 반쪽이 된다. 자동 저장은 내 차례마다 적으므로 폰에서는 드문 일이 아니다.
/// </remarks>
internal static class SafeFile
{
    public static void WriteAllText(string path, string text)
    {
        string temp = path + ".tmp";
        try
        {
            using (var to = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                to.Write(new UTF8Encoding(false).GetBytes(text));
                to.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temp); } catch (Exception inner) when (inner is IOException or UnauthorizedAccessException) { }   // 쓰다 만 것이 찬 디스크를 더 먹지 않게
            throw;
        }
    }
}
