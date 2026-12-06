using UnityEngine;

public class Define
{
    public enum eIngredient
    {
        Mushroom = 10100,
        Broccoli = 10200,
        Potato = 10300,
        Cheese = 10400,
        Basil = 10500,
        Carrot = 10600,
        Shrimp = 10700,
        Flour = 10800,
        Tomato = 10900,
        Onion = 11000,
        Nalchi = 11100,
        Honey = 11200,
        MandragoraRoot = 11300,
        Salt = 11400,
        Sugar = 11500,
        Parsley = 11600,
        Butter = 11700,
        Egg = 11800,
        Corn = 11900,
        Fish = 12000,
        Cabbage = 12100,
        Meat = 12200,
        Squid = 12300,
        Popcorn = 12400,
        OnionLiquid = 50001,
        HoneyLiquid = 50002,
        EggInside = 50003,
        Trash = 99999
    }

    public enum eToolId
    {
        KitchenKnife = 10,
        FryingPan = 20,
        Stove = 30,
        Pot = 40,
        Plate = 50,
        PrepTable = 60,
        JumpAssist = 70,
        Oven = 80,
        TrashCan = 90,
        CookingSubmit = 100,
    }

    public enum eStageCountStat
    {
        IngredientPrepped,     // 재료 하나의 손질을 완료했을 때
        CorrectDishMade,       // 레시피에 맞는 요리를 완성했을 때
        WrongDishMade,         // 레시피에 맞지 않는 요리를 완성했을 때
        DishSubmitted,         // 음식 제출이 성공했을 때
        PlayerStunned,         // 플레이어가 새로 기절 상태에 들어갔을 때
        ObjectThrown,          // 들고 있던 물건을 던졌을 때
        FellIntoPot,           // 마녀의 솥에 빠졌을 때
        TrappedInOven,         // 오븐 안에 있는 플레이어가 닫힌 문에 갇혔을 때
        FellIntoTrashCan,      // 쓰레기통에 빠졌을 때
        CornExplosionCaused,   // 플레이어가 옥수수 폭발을 일으켰을 때
        HitBySquidInk,         // 오징어 먹물에 맞았을 때
        NalchiStunned,         // 플레이어가 날치를 기절시켰을 때
        IngredientBroken,      // 플레이어가 재료를 깨뜨렸을 때
    }

    public static bool TryGetToolId(EntityCategory category, out eToolId toolId)
    {
        switch (category)
        {
            case EntityCategory.Knife:
                toolId = eToolId.KitchenKnife;
                return true;
            case EntityCategory.Pan:
                toolId = eToolId.FryingPan;
                return true;
            case EntityCategory.Plate:
                toolId = eToolId.Plate;
                return true;
            default:
                toolId = default;
                return false;
        }
    }

    public static bool TryGetEntityCategory(eToolId toolId, out EntityCategory category)
    {
        switch (toolId)
        {
            case eToolId.KitchenKnife:
                category = EntityCategory.Knife;
                return true;
            case eToolId.FryingPan:
                category = EntityCategory.Pan;
                return true;
            case eToolId.Plate:
                category = EntityCategory.Plate;
                return true;
            default:
                category = EntityCategory.None;
                return false;
        }
    }
}

