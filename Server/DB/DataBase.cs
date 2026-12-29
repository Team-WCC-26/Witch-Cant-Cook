using Newtonsoft.Json;
using Protocol;

namespace Server;

public class DataBase
{
    public IReadOnlyDictionary<int, IngredientData> Ingredients => _ingredients;
    public IReadOnlyDictionary<int, IngredientStatData> IngredientStats => _ingredientStats;
    public IReadOnlyDictionary<RecipeKey, int> IngredientCombinations => _ingredientCombinations;
    public IReadOnlyDictionary<int, ToolData> Tools => _tools;
    public IReadOnlyDictionary<int, DishData> Dishes => _dishes;
    //public IReadOnlyDictionary<IngredientStatePair, int> Recipes => _recipes;
    public IReadOnlyDictionary<int, List<IngredientGroup>> IngredientGroups => _ingredientGroups;
    public IReadOnlyDictionary<int, List<RecipeGroup>> RecipeGroups => _recipeGroups;
    public IReadOnlyDictionary<int, StageData> Stages => _stages;

    private readonly Dictionary<int, IngredientData> _ingredients = new();
    private readonly Dictionary<int, IngredientStatData> _ingredientStats = new();
    private readonly Dictionary<RecipeKey, int> _ingredientCombinations = new();
    private readonly Dictionary<int, ToolData> _tools = new();
    private readonly Dictionary<int, DishData> _dishes = new();
    //private readonly Dictionary<IngredientStatePair, int> _recipes = new();
    private readonly Dictionary<int, List<IngredientGroup>> _ingredientGroups = new();
    private readonly Dictionary<int, List<RecipeGroup>> _recipeGroups = new();
    private readonly Dictionary<int, StageData> _stages = new(); // stageNum 기준

    //private readonly Dictionary<IngredientStatePair, HashSet<RecipeKey>> _recipeCandidate = new();

    private readonly int[] RetryDelays =
    {
        1000,
        2000,
        3000,
        5000,
        10000
    };

    public bool IsInitialized { get; private set; }

    public async Task Init(string? dataDirectory = null)
    {
        if (!string.IsNullOrEmpty(dataDirectory))
        {
            InitFromDirectory(dataDirectory);
            return;
        }

        Console.WriteLine("DataBase Initilizing...");

        using (HttpClient client = new())
        {
            string url = "https://script.google.com/macros/s/AKfycbzTL3tVHIradyC9ZqIlz5agPNYQIhtxsQUYsWCxlvweYUPtpdaZEPfMzL8budqDN-t4/exec";
            string export = "?exportSheet=";
            string ingredient = "Ingredient";
            string stat = "Stat";
            string combination = "Combination";
            string tool = "Tool";
            string dish = "Recipe";
            string ingredientGroup = "IngredientGroup";
            string recipeGroup = "RecipeGroup";
            string stage = "Stage";

            string ingredientJson = await GetStringAsync(client, url + export + ingredient);
            string ingredientStatJson = await GetStringAsync(client, url + export + ingredient + stat);
            string combinationJson = await GetStringAsync(client, url + export + ingredient + combination);
            string toolJson = await GetStringAsync(client, url + export + tool);
            string dishJson = await GetStringAsync(client, url + export + dish);
            string ingredientGroupJson = await GetStringAsync(client, url + export + ingredientGroup);
            string recipeGroupJson = await GetStringAsync(client, url + export + recipeGroup);
            string stageJson = await GetStringAsync(client, url + export + stage);

            LoadAllJson(
                ingredientJson,
                ingredientStatJson,
                combinationJson,
                toolJson,
                dishJson,
                ingredientGroupJson,
                recipeGroupJson,
                stageJson);
        }

        IsInitialized = true;
        Console.WriteLine("DataBase Initilizing Complete!");
    }

    /// <summary>
    /// Unity 패키징 데이터 또는 오프라인 테스트용 로컬 JSON 디렉터리에서 동기 초기화한다.
    /// </summary>
    public void InitFromDirectory(string dataDirectory)
    {
        if (string.IsNullOrEmpty(dataDirectory) || !Directory.Exists(dataDirectory))
        {
            throw new DirectoryNotFoundException($"데이터 디렉터리를 찾을 수 없습니다: {dataDirectory}");
        }

        Console.WriteLine($"DataBase Initializing from directory: {dataDirectory}");

        string ingredientJson = ReadLocalSheetJson(dataDirectory, "Ingredient");
        string ingredientStatJson = ReadLocalSheetJson(dataDirectory, "IngredientStat");
        string combinationJson = ReadLocalSheetJson(dataDirectory, "IngredientCombination");
        string toolJson = ReadLocalSheetJson(dataDirectory, "Tool");
        string dishJson = ReadLocalSheetJson(dataDirectory, "Recipe");
        string ingredientGroupJson = ReadLocalSheetJson(dataDirectory, "IngredientGroup");
        string recipeGroupJson = ReadLocalSheetJson(dataDirectory, "RecipeGroup");
        string stageJson = ReadLocalSheetJson(dataDirectory, "Stage");

        LoadAllJson(
            ingredientJson,
            ingredientStatJson,
            combinationJson,
            toolJson,
            dishJson,
            ingredientGroupJson,
            recipeGroupJson,
            stageJson);

        IsInitialized = true;
        Console.WriteLine("DataBase Initilizing Complete!");
    }

    private static string ReadLocalSheetJson(string dataDirectory, string sheetName)
    {
        string path = Path.Combine(dataDirectory, $"{sheetName}.json");

        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"시트 JSON 파일을 찾을 수 없습니다: {path}", path);
        }

        return File.ReadAllText(path);
    }

    private void LoadAllJson(
        string ingredientJson,
        string ingredientStatJson,
        string combinationJson,
        string toolJson,
        string dishJson,
        string ingredientGroupJson,
        string recipeGroupJson,
        string stageJson)
    {
        // 재료 데이터 파싱
        _ingredients.Clear();

        foreach (var ingredientData in JsonConvert.DeserializeObject<List<IngredientData>>(ingredientJson) ?? new())
        {
            _ingredients[ingredientData.Id] = ingredientData;
        }

        // 재료 스탯 데이터 파싱
        _ingredientStats.Clear();

        foreach (var ingredientStatData in JsonConvert.DeserializeObject<List<IngredientStatData>>(ingredientStatJson) ?? new())
        {
            _ingredientStats[ingredientStatData.Id] = ingredientStatData;
        }

        // 재료 조합 데이터 파싱
        BuildRecipeData(JsonConvert.DeserializeObject<List<IngredientCombinationData>>(combinationJson) ?? new());

        // 도구 데이터 파싱
        _tools.Clear();

        foreach (var toolData in JsonConvert.DeserializeObject<List<ToolData>>(toolJson) ?? new())
        {
            _tools[toolData.Id] = toolData;
        }

        // 최종 요리 데이터 파싱
        _dishes.Clear();
        //_recipes.Clear();

        foreach (var dishData in JsonConvert.DeserializeObject<List<DishData>>(dishJson) ?? new())
        {
            _dishes[dishData.Id] = dishData;
            //_recipes[new(dishData.IngredientId, IngredientState.None)] = dishData.Id;
        }

        // 재료 그룹 파싱
        _ingredientGroups.Clear();

        foreach (var groupData in JsonConvert.DeserializeObject<List<IngredientGroup>>(ingredientGroupJson) ?? new())
        {
            if (!_ingredientGroups.TryGetValue(groupData.Difficulty, out var list))
            {
                list = new();
                _ingredientGroups[groupData.Difficulty] = list;
            }

            list.Add(groupData);
        }

        // 레시피 그룹 파싱
        _recipeGroups.Clear();

        foreach (var groupData in JsonConvert.DeserializeObject<List<RecipeGroup>>(recipeGroupJson) ?? new())
        {
            if (!_recipeGroups.TryGetValue(groupData.Difficulty, out var list))
            {
                list = new();
                _recipeGroups[groupData.Difficulty] = list;
            }

            list.Add(groupData);
        }

        // 스테이지 데이터 파싱
        _stages.Clear();

        foreach (var stageData in JsonConvert.DeserializeObject<List<StageData>>(stageJson) ?? new())
        {
            _stages[stageData.StageNum] = stageData;
        }
    }

    public bool TryGetIngredientStatById(int ingredientId, out IngredientStatData? statData)
    {
        statData = null;

        if (!Ingredients.TryGetValue(ingredientId, out var ingredient)) return false;
        if (!IngredientStats.TryGetValue(ingredient.StatId, out statData)) return false;

        return true;
    }

    public bool CheckCookEnable(int ingredientId, IngredientState state)
    {
        return (Ingredients[ingredientId].InvalidProcessFlag & state) != 0;
    }

    /*
    public bool TryGetRecipeCandiates(IngredientStatePair ingredient, out IReadOnlySet<RecipeKey> candidates)
    {
        if (_recipeCandidate.TryGetValue(ingredient, out var set))
        {
            candidates = set;
            return true;
        }

        candidates = null!;
        return false;
    }
    

    public bool CheckRecipeValid(IEnumerable<IngredientStatePair> ingredients)
    {
        var ingredientArray = ingredients.ToArray();

        if (ingredientArray.Length == 0) return false;

        List<HashSet<RecipeKey>> candidateSets = new(); // GC Spike 생기면 ArrayPool등으로 수정

        foreach (var ingredient in ingredientArray)
        {
            if (!_recipeCandidate.TryGetValue(ingredient, out var set)) return false;

            candidateSets.Add(set);
        }

        candidateSets.Sort((a, b) => a.Count.CompareTo(b.Count));

        HashSet<RecipeKey> result = new(candidateSets[0]);

        for (int i = 1; i < candidateSets.Count; i++)
        {
            result.IntersectWith(candidateSets[i]);

            if (result.Count == 0) return false;
        }

        return result.Count > 0;
    }
    */

    private void BuildRecipeData(List<IngredientCombinationData> combinationList)
    {
        _ingredientCombinations.Clear();
        //_recipeCandidate.Clear();

        var grouped = combinationList.GroupBy(x => x.ResultId);

        foreach (var group in grouped)
        {
            int resuldId = group.Key;

            int cnt = group.Sum(x => x.Amount);

            List<IngredientStatePair> ingredients = new();

            foreach (var info in group)
            {
                for (int i = 0; i < info.Amount; i++)
                {
                    ingredients.Add(new(info.IngredientId, info.ConditionFlag));
                }
            }

            RecipeKey recipeKey = new(ingredients);

            _ingredientCombinations[recipeKey] = resuldId;

            /*
            foreach (var ingredient in ingredients)
            {
                if (!_recipeCandidate.TryGetValue(ingredient, out var candidateSet))
                {
                    candidateSet = new();
                    _recipeCandidate[ingredient] = candidateSet;
                }

                candidateSet.Add(recipeKey);
            }
            */
        }
    }

    private async Task<string> GetStringAsync(HttpClient client, string requestUrl)
    {
        for (int i = 0; i < RetryDelays.Length; i++)
        {
            try
            {
                using HttpResponseMessage response = await client.GetAsync(requestUrl);

                if (response.IsSuccessStatusCode) return await response.Content.ReadAsStringAsync();

                Console.WriteLine($"Database request failed: {(int)response.StatusCode} {response.StatusCode}");
            }
            catch (HttpRequestException ex)
            {
                Console.WriteLine($"Database request failed: {ex.Message}");
            }

            Console.WriteLine($"Retrying in {RetryDelays[i] / 1000.0:F1}s...");

            await Task.Delay(RetryDelays[i]);
        }

        throw new Exception($"Failed to retrieve database: {requestUrl}");
    }
}
