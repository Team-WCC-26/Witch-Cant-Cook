using MemoryPack;

namespace Protocol;

[MemoryPackable]
[PacketId(PacketId.C_PlayerDamage)]
public partial class PlayerDamagePacket
{
    public string? PlayerId { get; set; }
    public int Damage { get; set; }
    public bool FromPlayer { get; set; } // 피해 출처가 다른 플레이어(팀원)에 의한 것인지 여부 (데미지 보고는 받는 사람만 하므로 받는 사람이 판정해 보고한다)
}

[MemoryPackable]
public partial class PlayerHpPacket
{
    public string? PlayerId { get; set; }
    public int Hp { get; set; }
}
