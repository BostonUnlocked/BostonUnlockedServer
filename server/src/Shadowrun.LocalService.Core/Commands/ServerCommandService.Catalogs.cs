using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using Cliffhanger.SRO.ServerClientCommons.Metagameplay;

namespace Shadowrun.LocalService.Core.Commands
{
    public sealed partial class ServerCommandService
    {
        public Dictionary<string, object> SearchItemsCatalog(string query, int limit)
        {
            if (limit <= 0) limit = 50;
            if (limit > 200) limit = 200;

            var data = GetOrLoadItemValidationData();
            if (data == null)
            {
                return new Dictionary<string, object>
                {
                    { "items", new object[0] },
                    { "variants", new object[0] },
                    { "totalItems", 0 },
                };
            }

            var needle = query != null ? query.Trim() : string.Empty;
            var hasQuery = !IsNullOrEmpty(needle);

            var matched = new List<KeyValuePair<int, string>>();
            foreach (var code in data.CanonicalItemCodeByCode.Values)
            {
                if (IsNullOrEmpty(code))
                {
                    continue;
                }

                if (!hasQuery)
                {
                    matched.Add(new KeyValuePair<int, string>(0, code));
                    continue;
                }

                var score = ScoreMatch(code, needle);
                if (score < int.MaxValue)
                {
                    matched.Add(new KeyValuePair<int, string>(score, code));
                }
            }

            matched.Sort(delegate (KeyValuePair<int, string> left, KeyValuePair<int, string> right)
            {
                var cmp = left.Key.CompareTo(right.Key);
                return cmp != 0 ? cmp : string.Compare(left.Value, right.Value, StringComparison.OrdinalIgnoreCase);
            });

            var itemsOut = new List<object>();
            var usedCategories = new HashSet<int>();
            var take = Math.Min(limit, matched.Count);
            for (var i = 0; i < take; i++)
            {
                var code = matched[i].Value;
                var category = 0;
                data.ItemCategoryByCode.TryGetValue(code, out category);
                if (category > 0)
                {
                    usedCategories.Add(category);
                }

                itemsOut.Add(new Dictionary<string, object>
                {
                    { "itemCode", code },
                    { "itemCategory", category },
                });
            }

            var variantsOut = new List<object>();
            var sortedVariantIds = data.VariantCompatibleCategories.Keys.OrderBy(id => id).ToArray();
            for (var i = 0; i < sortedVariantIds.Length; i++)
            {
                var variantId = sortedVariantIds[i];
                if (variantId < 2 || variantId > 405)
                {
                    continue;
                }

                HashSet<int> cats;
                if (!data.VariantCompatibleCategories.TryGetValue(variantId, out cats) || cats == null || cats.Count == 0)
                {
                    continue;
                }

                if (hasQuery && usedCategories.Count > 0)
                {
                    var anyRelevant = false;
                    foreach (var c in cats)
                    {
                        if (usedCategories.Contains(c))
                        {
                            anyRelevant = true;
                            break;
                        }
                    }
                    if (!anyRelevant)
                    {
                        continue;
                    }
                }

                variantsOut.Add(new Dictionary<string, object>
                {
                    { "variantId", variantId },
                    { "quality", variantId <= 319 ? 1 : 2 },
                    { "compatibleCategories", cats.OrderBy(c => c).ToArray() },
                });
            }

            return new Dictionary<string, object>
            {
                { "totalItems", matched.Count },
                { "items", itemsOut.ToArray() },
                { "variants", variantsOut.ToArray() },
            };
        }

        public Dictionary<string, object> GetMainCampaignMissionsCatalog()
        {
            var storyline = GetOrLoadMainCampaignStoryline();
            if (storyline == null || storyline.OrderedMissionIds == null)
            {
                return new Dictionary<string, object>
                {
                    { "missions", new object[0] },
                };
            }

            var missionsOut = new List<object>(storyline.OrderedMissionIds.Count);
            for (var i = 0; i < storyline.OrderedMissionIds.Count; i++)
            {
                var missionId = storyline.OrderedMissionIds[i];
                var chapterIndex = 0;
                storyline.ChapterIndexByMissionId.TryGetValue(missionId, out chapterIndex);
                var hub = chapterIndex >= 0 && chapterIndex < storyline.Chapters.Count && storyline.Chapters[chapterIndex] != null
                    ? (storyline.Chapters[chapterIndex].Hub ?? string.Empty)
                    : string.Empty;
                var isSide = storyline.SideMissionIds.Contains(missionId);

                missionsOut.Add(new Dictionary<string, object>
                {
                    { "orderedIndex", i },
                    { "chapterIndex", chapterIndex },
                    { "hubId", hub },
                    { "missionId", missionId },
                    { "isSideMission", isSide },
                });
            }

            return new Dictionary<string, object>
            {
                { "missions", missionsOut.ToArray() },
            };
        }

        internal bool TryResolveItemValidationInfo(string itemCode, out bool isValidItemCode, out string canonicalItemCode, out int itemCategory)
        {
            isValidItemCode = false;
            canonicalItemCode = null;
            itemCategory = 0;

            if (IsNullOrEmpty(itemCode))
            {
                return false;
            }

            var data = GetOrLoadItemValidationData();
            if (data == null)
            {
                return false;
            }

            isValidItemCode = data.CanonicalItemCodeByCode.TryGetValue(itemCode, out canonicalItemCode) && !IsNullOrEmpty(canonicalItemCode);
            if (!isValidItemCode)
            {
                return true;
            }

            data.ItemCategoryByCode.TryGetValue(canonicalItemCode, out itemCategory);
            return true;
        }

        internal bool TryResolveVariantCompatibility(int variantId, int itemCategory, out bool variantExists, out bool compatible)
        {
            variantExists = false;
            compatible = false;

            var data = GetOrLoadItemValidationData();
            if (data == null)
            {
                return false;
            }

            HashSet<int> categories;
            if (!data.VariantCompatibleCategories.TryGetValue(variantId, out categories) || categories == null)
            {
                return true;
            }

            variantExists = true;
            compatible = itemCategory > 0 && categories.Contains(itemCategory);
            return true;
        }

        internal bool TryResolveMainCampaignMissionPlan(string missionId, StoryMissionstate targetState, out MainCampaignMissionPlan plan, out string error)
        {
            plan = null;
            error = null;

            if (IsNullOrEmpty(missionId))
            {
                error = "Mission id is required.";
                return false;
            }

            var storyline = GetOrLoadMainCampaignStoryline();
            if (storyline == null || storyline.Chapters == null || storyline.Chapters.Count == 0 || storyline.OrderedMissionIds == null || storyline.OrderedMissionIds.Count == 0)
            {
                error = "Main campaign mission data is unavailable (static-data).";
                return false;
            }

            var missionKey = missionId.Trim();
            int targetOrderedIndex;
            if (!storyline.OrderedIndexByMissionId.TryGetValue(missionKey, out targetOrderedIndex) || targetOrderedIndex < 0)
            {
                var suggestions = new List<string>();
                for (var i = 0; i < storyline.OrderedMissionIds.Count; i++)
                {
                    var candidate = storyline.OrderedMissionIds[i];
                    if (IsNullOrEmpty(candidate)) continue;
                    if (candidate.IndexOf(missionKey, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        suggestions.Add(candidate);
                        if (suggestions.Count >= 5) break;
                    }
                }

                error = suggestions.Count > 0
                    ? ("Unknown mission '" + missionId + "'. Similar: " + string.Join(", ", suggestions.ToArray()) + ".")
                    : ("Unknown mission '" + missionId + "'.");
                return false;
            }

            int targetChapterIndex;
            if (!storyline.ChapterIndexByMissionId.TryGetValue(missionKey, out targetChapterIndex) || targetChapterIndex < 0 || targetChapterIndex >= storyline.Chapters.Count)
            {
                error = "Unable to resolve chapter for mission '" + missionId + "'.";
                return false;
            }

            var missionStates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < storyline.OrderedMissionIds.Count; i++)
            {
                var currentMission = storyline.OrderedMissionIds[i];
                if (IsNullOrEmpty(currentMission))
                {
                    continue;
                }

                if (i < targetOrderedIndex)
                {
                    missionStates[currentMission] = StoryMissionstate.Completed.ToString();
                    continue;
                }

                if (i == targetOrderedIndex)
                {
                    missionStates[currentMission] = targetState.ToString();
                    break;
                }

                break;
            }

            var targetHub = storyline.Chapters[targetChapterIndex] != null ? storyline.Chapters[targetChapterIndex].Hub : null;
            var completedBefore = targetOrderedIndex;
            var clearedAfter = storyline.OrderedMissionIds.Count - targetOrderedIndex - 1;
            if (clearedAfter < 0) clearedAfter = 0;

            plan = new MainCampaignMissionPlan
            {
                TargetMissionId = storyline.OrderedMissionIds[targetOrderedIndex],
                TargetMissionState = targetState.ToString(),
                TargetChapterIndex = targetChapterIndex,
                TargetHub = targetHub,
                CompletedBeforeCount = completedBefore,
                ClearedAfterCount = clearedAfter,
                MissionStates = missionStates,
            };
            return true;
        }

        private ItemValidationData GetOrLoadItemValidationData()
        {
            var staticDataDir = _options != null ? _options.StaticDataDir : null;
            if (IsNullOrEmpty(staticDataDir) || !Directory.Exists(staticDataDir))
            {
                return null;
            }

            lock (ItemValidationDataLock)
            {
                if (_itemValidationData != null && string.Equals(_itemValidationDataSourceDir, staticDataDir, StringComparison.OrdinalIgnoreCase))
                {
                    return _itemValidationData;
                }

                var loaded = LoadItemValidationData(staticDataDir);
                if (loaded != null && loaded.CanonicalItemCodeByCode.Count > 0)
                {
                    _itemValidationData = loaded;
                    _itemValidationDataSourceDir = staticDataDir;
                }
                return loaded;
            }
        }

        private ItemValidationData LoadItemValidationData(string staticDataDir)
        {
            try
            {
                var path = Path.Combine(staticDataDir, "metagameplay.json");
                if (!File.Exists(path))
                {
                    return null;
                }

                var json = File.ReadAllText(path);
                if (IsNullOrEmpty(json))
                {
                    return null;
                }

                var serializer = new JavaScriptSerializer();
                serializer.MaxJsonLength = int.MaxValue;
                serializer.RecursionLimit = 100;

                var root = serializer.DeserializeObject(json);
                var result = new ItemValidationData();
                CollectItemValidationData(root, result);
                return result.CanonicalItemCodeByCode.Count > 0 ? result : null;
            }
            catch (Exception ex)
            {
                LogAdminEvent(new
                {
                    ts = RequestLogger.UtcNowIso(),
                    type = "command-item-validation",
                    action = "load-failed",
                    staticDataDir = staticDataDir,
                    error = ex.Message,
                });
                return null;
            }
        }

        private static void CollectItemValidationData(object node, ItemValidationData result)
        {
            if (node == null || result == null)
            {
                return;
            }

            var dict = node as IDictionary;
            if (dict != null)
            {
                var typeName = GetStringValue(dict, "TypeName");
                var idText = GetStringValue(dict, "Id");
                if (!IsNullOrEmpty(typeName)
                    && typeName.IndexOf("ItemDefinition", StringComparison.OrdinalIgnoreCase) >= 0
                    && !IsNullOrEmpty(idText))
                {
                    if (!result.CanonicalItemCodeByCode.ContainsKey(idText))
                    {
                        result.CanonicalItemCodeByCode[idText] = idText;
                    }

                    var itemCategory = 0;
                    if (TryGetIntValue(dict, "ItemCategory", out itemCategory)
                        || TryGetIntValue(dict, "ItemCategoryId", out itemCategory)
                        || TryGetIntValue(dict, "ItemTypeId", out itemCategory)
                        || TryGetIntValue(dict, "SkillTreeId", out itemCategory))
                    {
                        result.ItemCategoryByCode[idText] = itemCategory;
                    }
                }

                var hasCompatible = dict.Contains("CompatibleCategories");
                var variantId = 0;
                if (hasCompatible && dict.Contains("Id") && TryGetInt(dict["Id"], out variantId))
                {
                    var compatibleCategories = ToIntSet(dict["CompatibleCategories"]);
                    if (compatibleCategories != null && compatibleCategories.Count > 0)
                    {
                        result.VariantCompatibleCategories[variantId] = compatibleCategories;
                    }
                }

                foreach (DictionaryEntry entry in dict)
                {
                    CollectItemValidationData(entry.Value, result);
                }

                return;
            }

            var array = node as object[];
            if (array != null)
            {
                for (var i = 0; i < array.Length; i++)
                {
                    CollectItemValidationData(array[i], result);
                }
                return;
            }

            var list = node as ArrayList;
            if (list != null)
            {
                for (var i = 0; i < list.Count; i++)
                {
                    CollectItemValidationData(list[i], result);
                }
            }
        }

        private MainCampaignStoryline GetOrLoadMainCampaignStoryline()
        {
            var staticDataDir = _options != null ? _options.StaticDataDir : null;
            if (IsNullOrEmpty(staticDataDir) || !Directory.Exists(staticDataDir))
            {
                return null;
            }

            lock (MainCampaignStorylineLock)
            {
                if (_mainCampaignStoryline != null && string.Equals(_mainCampaignStorylineSourceDir, staticDataDir, StringComparison.OrdinalIgnoreCase))
                {
                    return _mainCampaignStoryline;
                }

                var loaded = LoadMainCampaignStoryline(staticDataDir);
                if (loaded != null && loaded.OrderedMissionIds.Count > 0)
                {
                    _mainCampaignStoryline = loaded;
                    _mainCampaignStorylineSourceDir = staticDataDir;
                }
                return loaded;
            }
        }

        private static MainCampaignStoryline LoadMainCampaignStoryline(string staticDataDir)
        {
            var metagameplayPath = Path.Combine(staticDataDir, "metagameplay.json");
            if (!File.Exists(metagameplayPath))
            {
                return null;
            }

            object root;
            try
            {
                var json = File.ReadAllText(metagameplayPath);
                if (IsNullOrEmpty(json)) return null;
                var serializer = new JavaScriptSerializer();
                serializer.MaxJsonLength = int.MaxValue;
                serializer.RecursionLimit = 100;
                root = serializer.DeserializeObject(json);
            }
            catch
            {
                return null;
            }

            var components = CoerceObjectArray(root);
            if (components == null || components.Length == 0)
            {
                return null;
            }

            for (var i = 0; i < components.Length; i++)
            {
                var comp = components[i] as IDictionary;
                if (comp == null || !comp.Contains("Storylines") || comp["Storylines"] == null)
                {
                    continue;
                }

                var storylines = CoerceObjectArray(comp["Storylines"]);
                if (storylines == null) continue;

                for (var s = 0; s < storylines.Length; s++)
                {
                    var storylineDict = storylines[s] as IDictionary;
                    if (storylineDict == null) continue;

                    var technicalName = storylineDict.Contains("TechnicalName") ? (storylineDict["TechnicalName"] as string) : null;
                    if (!string.Equals(technicalName, "Main Campaign", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var result = new MainCampaignStoryline();
                    var chapters = CoerceObjectArray(storylineDict.Contains("Chapters") ? storylineDict["Chapters"] : null) ?? new object[0];
                    for (var c = 0; c < chapters.Length; c++)
                    {
                        var chapterDict = chapters[c] as IDictionary;
                        if (chapterDict == null) continue;

                        var chapter = new MainCampaignChapter
                        {
                            Index = c,
                            Hub = chapterDict.Contains("Hub") ? (chapterDict["Hub"] as string) : null,
                        };

                        var missionRefs = CoerceObjectArray(chapterDict.Contains("RequiredMissionsForNextChapter") ? chapterDict["RequiredMissionsForNextChapter"] : null);
                        if (missionRefs != null)
                        {
                            for (var m = 0; m < missionRefs.Length; m++)
                            {
                                var missionRef = missionRefs[m] as IDictionary;
                                var missionId = missionRef != null && missionRef.Contains("Mission") ? (missionRef["Mission"] as string) : null;
                                if (IsNullOrEmpty(missionId)) continue;

                                if (!result.ChapterIndexByMissionId.ContainsKey(missionId))
                                {
                                    result.ChapterIndexByMissionId[missionId] = c;
                                }
                                if (!result.OrderedIndexByMissionId.ContainsKey(missionId))
                                {
                                    result.OrderedIndexByMissionId[missionId] = result.OrderedMissionIds.Count;
                                    result.OrderedMissionIds.Add(missionId);
                                }
                            }
                        }

                        var sideMissionRefs = CoerceObjectArray(chapterDict.Contains("SideMissions") ? chapterDict["SideMissions"] : null);
                        if (sideMissionRefs != null)
                        {
                            for (var sm = 0; sm < sideMissionRefs.Length; sm++)
                            {
                                var sideMissionRef = sideMissionRefs[sm] as IDictionary;
                                var sideMissionId = sideMissionRef != null && sideMissionRef.Contains("Mission") ? (sideMissionRef["Mission"] as string) : null;
                                if (IsNullOrEmpty(sideMissionId)) continue;

                                result.SideMissionIds.Add(sideMissionId);
                                if (!result.ChapterIndexByMissionId.ContainsKey(sideMissionId))
                                {
                                    result.ChapterIndexByMissionId[sideMissionId] = c;
                                }
                                if (!result.OrderedIndexByMissionId.ContainsKey(sideMissionId))
                                {
                                    result.OrderedIndexByMissionId[sideMissionId] = result.OrderedMissionIds.Count;
                                    result.OrderedMissionIds.Add(sideMissionId);
                                }
                            }
                        }

                        result.Chapters.Add(chapter);
                    }

                    return result;
                }
            }

            return null;
        }

        private static object[] CoerceObjectArray(object raw)
        {
            if (raw == null) return null;
            var rootDict = raw as IDictionary;
            if (rootDict != null && rootDict.Contains("Components") && rootDict["Components"] != null)
            {
                raw = rootDict["Components"];
            }
            var arr = raw as object[];
            if (arr != null) return arr;
            var list = raw as ArrayList;
            if (list == null) return null;
            var copy = new object[list.Count];
            list.CopyTo(copy);
            return copy;
        }

        private static string GetStringValue(IDictionary dict, string key)
        {
            if (dict == null || IsNullOrEmpty(key) || !dict.Contains(key) || dict[key] == null) return null;
            return dict[key] as string;
        }

        private static bool TryGetIntValue(IDictionary dict, string key, out int value)
        {
            value = 0;
            if (dict == null || IsNullOrEmpty(key) || !dict.Contains(key)) return false;
            return TryGetInt(dict[key], out value);
        }

        private static bool TryGetInt(object rawValue, out int value)
        {
            value = 0;
            if (rawValue == null) return false;
            if (rawValue is int) { value = (int)rawValue; return true; }
            if (rawValue is long)
            {
                var l = (long)rawValue;
                if (l < int.MinValue || l > int.MaxValue) return false;
                value = (int)l;
                return true;
            }
            if (rawValue is double)
            {
                var d = (double)rawValue;
                if (d < int.MinValue || d > int.MaxValue || Math.Floor(d) != d) return false;
                value = (int)d;
                return true;
            }
            if (rawValue is decimal)
            {
                var dec = (decimal)rawValue;
                if (dec < int.MinValue || dec > int.MaxValue || Math.Truncate(dec) != dec) return false;
                value = (int)dec;
                return true;
            }
            var asString = rawValue as string;
            return !IsNullOrEmpty(asString) && int.TryParse(asString, out value);
        }

        private static HashSet<int> ToIntSet(object raw)
        {
            var result = new HashSet<int>();
            if (raw == null) return result;
            var arr = raw as object[];
            if (arr != null)
            {
                for (var i = 0; i < arr.Length; i++)
                {
                    int value;
                    if (TryGetInt(arr[i], out value)) result.Add(value);
                }
                return result;
            }
            var list = raw as ArrayList;
            if (list != null)
            {
                for (var i = 0; i < list.Count; i++)
                {
                    int value;
                    if (TryGetInt(list[i], out value)) result.Add(value);
                }
            }
            return result;
        }
    }
}
