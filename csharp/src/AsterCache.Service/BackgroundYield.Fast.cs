using AsterCache.Windows;

namespace AsterCache.Service;

/// 되돌리기 결과의 집계 (로그 한 줄을 만드는 데만 씁니다). 쓰기에 실패한 것은 사유별로 같은 칸에 셉니다.
internal sealed class YieldTally
{
    public int Denied; // 쓰기 실패 사유: 접근 거부
    public int Ended; // 그 사이 끝났거나 번호를 다른 프로세스가 이어받아 쓰지 않은 것
    public int Other; // 그 밖의 쓰기 실패
    public int Pending; // 되돌리지 못하고 기록에 남겨 다시 시도할 항목 (조회 불명·접근 거부 등)
    public int Changed; // 되돌릴 때 현재 값이 서비스가 적용한 값이 아니라 (프로그램이 스스로 바꿈) 건드리지 않은 수

    public int Failed => Denied + Ended + Other;

    private readonly SortedSet<string> _otherCodes = []; // "그 밖" 실패의 오류 번호 (같은 번호는 한 번만)

    public string FailureText => $"{Failed} failed ({Denied} access denied, {Ended} ended, {Other} other{(_otherCodes.Count == 0 ? string.Empty : ": " + string.Join(", ", _otherCodes))})";

    /// 되돌리기 한 줄에 덧붙일 말 (할 말이 없으면 빈 문자열).
    public string RestoreText => Failed + Pending + Changed == 0 ? string.Empty : $", {Pending} left pending for a retry, {Changed} left alone because the program changed them, {FailureText}";

    public void Count(ProcessWriteOutcome outcome)
    {
        Count(outcome.Result);
        if (outcome.Result == WriteResult.Failed && outcome.Error.CodeText.Length > 0)
        {
            _ = _otherCodes.Add(outcome.Error.CodeText);
        }
    }

    public void Count(WriteResult result)
    {
        switch (result)
        {
            case WriteResult.Denied:
                Denied++;
                break;
            case WriteResult.Ended:
                Ended++;
                break;
            case WriteResult.Failed:
                Other++;
                break;
            case WriteResult.Changed:
                Changed++;
                break;
        }
    }
}

/// BackgroundYield 의 시스템 프로세스 조회: 부모 번호와 생성 시각을 프로세스를 열지 않고 읽어, 물려받은 자식의 부모가 낮춘 기록의 같은 프로세스인지 확인하는 데 씁니다.
public sealed partial class BackgroundYield
{
    private readonly List<ProcessUsage> _scan = []; // 한 번 읽은 시스템 조회 결과 (부모 번호와 생성 시각 포함, 프로세스를 열지 않음)
    private Dictionary<int, ProcessUsage>? _scanByPid;
    private bool _scanRead;
    private bool _scanOk; // 읽은 조회가 성공했는가

    private bool ReadScan()
    {
        if (!_scanRead)
        {
            _scanRead = true;
            _scanByPid = null;
            _scanOk = env.Usage(_scan);
        }

        return _scanOk;
    }

    // 번호별 색인은 필요할 때만 만듭니다: 조회를 읽은 뒤 대상을 열기까지의 간격에 색인 만들기가 들어가지 않게.
    private Dictionary<int, ProcessUsage>? ScanByPid()
    {
        if (!ReadScan())
        {
            return null;
        }

        if (_scanByPid is null)
        {
            Dictionary<int, ProcessUsage> byPid = [];
            foreach (ProcessUsage u in _scan)
            {
                _ = byPid.TryAdd(u.Pid, u);
            }

            _scanByPid = byPid;
        }

        return _scanByPid;
    }
}
