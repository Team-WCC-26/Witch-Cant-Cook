using Protocol;

namespace Server;

/// <summary>
/// 플레이어별 요리 칭호 스탯 카운터
/// <para/> 스테이지 동안 누적되며, Player 객체가 재접속 시에도 재사용되므로 유예/재접속 중에도 값이 유지된다
/// <para/> 샤드 작업 스레드에서만 접근한다 (동기화 없음)
/// </summary>
public class PlayerTitleStat
{
    // TitleStatType 항목 수 (0~15)
    private const int StatTypeCount = 16;

    private readonly float[] _values = new float[StatTypeCount];

    // 스테이지 시작 시 누적값을 초기화한다
    public void Reset()
    {
        Array.Clear(_values, 0, _values.Length);
    }

    // 스탯 누적 (0 이하/유한하지 않은 값은 무시한다)
    public void Add(TitleStatType type, float amount)
    {
        if (amount <= 0f || !float.IsFinite(amount)) return;

        _values[(int)type] += amount;
    }

    // 스탯 조회
    public float Get(TitleStatType type)
    {
        return _values[(int)type];
    }
}
