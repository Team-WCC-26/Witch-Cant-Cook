using System.Text;
using Newtonsoft.Json;
using Protocol;

namespace Server;

public class DataBase
{
    public const string DefaultSheetExportBaseUrl =
        "https://script.google.com/macros/s/AKfycbzTL3tVHIradyC9ZqIlz5agPNYQIhtxsQUYsWCxlvweYUPtpdaZEPfMzL8budqDN-t4/exec";

    // (로컬 저장 파일명, Google Apps Script exportSheet 쿼리명) — 순서 고정
    private static readonly (string FileName, string ExportQueryName)[] SheetDefinitions =
    {
        ("Ingredient", "Ingredient"),
        ("IngredientStat", "IngredientStat"),
        ("IngredientCombination", "IngredientCombination"),
        ("Tool", "Tool"),
        ("Recipe", "Recipe"),
        ("IngredientGroup", "IngredientGroup"),
        ("RecipeGroup", "RecipeGroup"),
        ("Stage", "Stage"),
    };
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

    public async Task Init(string? dataDirectory = null, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrEmpty(dataDirectory))
        {
            InitFromDirectory(dataDirectory);
            return;
        }

        Console.WriteLine("DataBase Initilizing (parallel Task.WhenAll)...");

        string[] sheetJsons = await FetchAllSheetsParallelAsync(cancellationToken).ConfigureAwait(false);

        LoadAllJson(
            sheetJsons[0],
            sheetJsons[1],
            sheetJsons[2],
            sheetJsons[3],
            sheetJsons[4],
            sheetJsons[5],
            sheetJsons[6],
            sheetJsons[7]);

        IsInitialized = true;
        Console.WriteLine("DataBase Initilizing Complete!");
    }

    /// <summary>
    /// Google Apps Script에서 서버 전용 시트 8종을 Task.WhenAll로 병렬 fetch한 뒤,
    /// 파싱 검증을 통과한 경우에만 지정 디렉터리(예: Assets/StreamingAssets/ServerData)에 JSON 파일로 저장한다.
    /// </summary>
    public static async Task<DataBase> FetchAndSaveToDirectoryAsync(
        string outputDirectory,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            throw new ArgumentException("저장 디렉터리 경로가 비어 있습니다.", nameof(outputDirectory));
        }

        DataBase validatedDb = new();
        string[] sheetJsons = await validatedDb.FetchAllSheetsParallelAsync(cancellationToken).ConfigureAwait(false);

        // 디스크를 덮어쓰기 전에 8종 JSON이 모두 정상 역직렬화되는지 선검증한다
        validatedDb.LoadAllJson(
            sheetJsons[0],
            sheetJsons[1],
            sheetJsons[2],
            sheetJsons[3],
            sheetJsons[4],
            sheetJsons[5],
            sheetJsons[6],
            sheetJsons[7]);
        validatedDb.IsInitialized = true;

        Directory.CreateDirectory(outputDirectory);
        UTF8Encoding utf8NoBom = new(false);

        for (int i = 0; i < SheetDefinitions.Length; i++)
        {
            string filePath = Path.Combine(outputDirectory, $"{SheetDefinitions[i].FileName}.json");
            File.WriteAllText(filePath, sheetJsons[i], utf8NoBom);
        }

        Console.WriteLine($"[DataBase] 서버 전용 JSON {SheetDefinitions.Length}종 저장 완료: {outputDirectory}");
        return validatedDb;
    }

    private async Task<string[]> FetchAllSheetsParallelAsync(CancellationToken cancellationToken)
    {
        using HttpClient client = new();

        Task<string>[] fetchTasks = new Task<string>[SheetDefinitions.Length];

        for (int i = 0; i < SheetDefinitions.Length; i++)
        {
            string requestUrl = $"{DefaultSheetExportBaseUrl}?exportSheet={SheetDefinitions[i].ExportQueryName}";
            fetchTasks[i] = GetStringAsync(client, requestUrl, cancellationToken);
        }

        return await Task.WhenAll(fetchTasks).ConfigureAwait(false);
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

    private async Task<string> GetStringAsync(
        HttpClient client,
        string requestUrl,
        CancellationToken cancellationToken = default)
    {
        for (int i = 0; i < RetryDelays.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                using HttpResponseMessage response = await client.GetAsync(requestUrl, cancellationToken).ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                }

                Console.WriteLine($"Database request failed: {(int)response.StatusCode} {response.StatusCode}");
            }
            catch (HttpRequestException ex)
            {
                Console.WriteLine($"Database request failed: {ex.Message}");
            }

            Console.WriteLine($"Retrying in {RetryDelays[i] / 1000.0:F1}s...");

            await Task.Delay(RetryDelays[i], cancellationToken).ConfigureAwait(false);
        }

        throw new Exception($"Failed to retrieve database: {requestUrl}");
    }
}
