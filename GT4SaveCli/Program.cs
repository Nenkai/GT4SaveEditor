// gt4save-cli: headless read/write of a GT4 save folder (the folder form: <NAME>GAMEDATA + garage), for the GT4Recomp fork
// launcher. It covers what the GT4SaveEditor window does, section by section.
//   gt4save-cli info  <save folder>                          -> JSON on stdout (see Info)
//   gt4save-cli apply <save folder> <changes.json> <out folder>
//      loads <save folder>, applies the changes, writes the result to <out folder> (never in place), reloads <out folder>
//      and checks that (1) it reads back exactly as the edited save in memory and (2) every section the changes do not
//      name reads as before. Exit 0 only then.
//   gt4save-cli convert <save folder> <type> <out folder>    -> the save converted to another region (GT4_US, GT4_EU...)
// Exit codes: 0 ok, 1 usage, 2 load/save error, 3 read-back mismatch. Errors are JSON on stdout: {"error": "..."}.
//
// Changes (every key optional; unknown keys are refused, so nothing is half-applied):
//   money: n                     day: n (days since the game's first day)
//   profile: {user_name, total_prize_money, total_prize_cars, aspec_distance_m, bspec_distance_m, withdrawn_gt3, withdrawn_gt4p}
//   options: {<option name>: value}          (the names and kinds that info lists under "options")
//   events: [{index, type?, result?, current?, license?, score?}]   (index = the event's database index; names of EventType/Result)
//   presents: {"<index>": true|false}         (indices that info lists under presents.cars / presents.courses)
//   used_car: {week?, soldout?: {"<index>": true|false}}
//   garage: {wipe?: true, remove?: [slot...], add?: [{code, variation}], add_all_missing?: true, riding?: slot}
//   current_car: {status?: {odometer, engine_life, oil_life, dirtiness, body_life, everlasting}, sheets?: [{<field>: n}, ...]}
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using GT4SaveEditor.Database;
using PDTools.Enums.PS2;
using PDTools.SaveFile.GT4;
using PDTools.SaveFile.GT4.Option;
using PDTools.SaveFile.GT4.UserProfile;
using PDTools.Structures;
using PDTools.Structures.PS2;

static class Program
{
    static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    static int Main(string[] args)
    {
        try
        {
            if (args.Length == 2 && args[0] == "info")
            {
                var save = GT4Save.Load(args[1]);
                return Print(Info(save, Databases.For(save.Type)));
            }
            // Test aid: the decrypted game data buffer, to compare two saves byte for byte.
            if (args.Length == 3 && args[0] == "decrypt")
            {
                if (!GT4GameData.DecryptGameDataBuffer(File.ReadAllBytes(args[1]), out Memory<byte> buffer, out _))
                    return Fail(2, "cannot decrypt");
                File.WriteAllBytes(args[2], buffer.ToArray());
                return 0;
            }
            // Test aid: the garage file's decrypted 0x40-byte header, as hex.
            if (args.Length == 2 && args[0] == "garage-header")
            {
                var save = GT4Save.Load(args[1]);
                byte[] raw = File.ReadAllBytes(Path.Combine(args[1], "garage"));
                save.GarageFile.decryptHeader(raw.AsMemory(0, GarageFile.GarageFileHeaderSize), save.GameData.Profile.Garage.UniqueID);
                Console.WriteLine(System.Convert.ToHexString(raw, 0, GarageFile.GarageFileHeaderSize));
                return 0;
            }
            if (args.Length == 4 && args[0] == "apply")
                return Apply(args[1], args[2], args[3]);
            if (args.Length == 4 && args[0] == "convert")
                return Convert(args[1], args[2], args[3]);
            Console.Error.WriteLine("usage: gt4save-cli info <save folder> | apply <save folder> <changes.json> <out folder> | convert <save folder> <type> <out folder>");
            return 1;
        }
        catch (Exception e)
        {
            Print(new JsonObject { ["error"] = e.Message });
            return 2;
        }
    }

    static int Print(JsonNode node)
    {
        Console.WriteLine(node.ToJsonString(Pretty));
        return 0;
    }

    static int Fail(int code, string message)
    {
        Print(new JsonObject { ["error"] = message });
        return code;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Reading

    static int DayOf(UserProfileGT4 profile) => (int)(profile.Calendar.Date - Calendar.GetOriginDate()).TotalDays;

    static JsonObject Info(GT4Save save, Databases db)
    {
        var profile = save.GameData.Profile;
        var garage = profile.Garage;
        return new JsonObject
        {
            ["type"] = save.Type.ToString(),
            ["game_data_name"] = save.GameDataName,
            ["old_crypto"] = save.GameData.UseOldRandomUpdateCrypto,
            // The summary the launcher showed first (kept flat).
            ["user_name"] = profile.UserName,
            ["money"] = save.GarageFile.Money,
            ["day"] = DayOf(profile),
            ["date"] = profile.Calendar.Date.ToString("yyyy-MM-dd"),
            ["date_raw"] = profile.Calendar.DateRaw,
            ["cars"] = garage.GetCarCount(),
            ["riding_car_index"] = garage.RidingCarIndex,
            ["total_prize_money"] = profile.TotalPrizeMoney,
            ["total_prize_cars"] = profile.TotalPrizeCars,
            ["aspec_distance_m"] = profile.TotalASpecDistanceMeters,
            ["bspec_distance_m"] = profile.TotalBSpecDistanceMeters,
            // Sections.
            ["profile"] = ProfileInfo(profile),
            ["options"] = OptionsInfo(save.GameData.Option),
            ["events"] = EventsInfo(profile, db),
            ["garage"] = GarageInfo(garage, db),
            ["current_car"] = CurrentCarInfo(garage, db),
            ["presents"] = PresentsInfo(profile, db),
            ["used_car"] = UsedCarInfo(profile, db),
            ["catalog"] = db.Catalog(),
            ["enums"] = new JsonObject
            {
                ["event_type"] = Names<EventType>(),
                ["result"] = Names<Result>(),
            },
        };
    }

    static JsonArray Names<T>() where T : struct, Enum => new(Enum.GetNames<T>().Select(n => (JsonNode)n).ToArray());

    static JsonObject ProfileInfo(UserProfileGT4 p) => new()
    {
        ["user_name"] = p.UserName,
        ["total_prize_money"] = p.TotalPrizeMoney,
        ["total_prize_cars"] = p.TotalPrizeCars,
        ["aspec_distance_m"] = p.TotalASpecDistanceMeters,
        ["bspec_distance_m"] = p.TotalBSpecDistanceMeters,
        ["withdrawn_gt3"] = p.WithdrawnGT3,
        ["withdrawn_gt4p"] = p.WithdrawnGT4P,
    };

    /// The editor's Option tab is a property grid over OptionGT4: the plain values (numbers, switches, choices) are listed
    /// here in declaration order. Raw byte blocks, nested structures and the online address are left out.
    static IEnumerable<PropertyInfo> OptionProperties() => typeof(OptionGT4)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.CanRead && p.CanWrite && (p.PropertyType == typeof(int) || p.PropertyType == typeof(bool) || p.PropertyType.IsEnum))
        .OrderBy(p => p.MetadataToken);

    static JsonArray OptionsInfo(OptionGT4 option)
    {
        var list = new JsonArray();
        foreach (var p in OptionProperties())
        {
            var value = p.GetValue(option);
            var item = new JsonObject { ["name"] = p.Name };
            if (p.PropertyType == typeof(bool)) { item["kind"] = "bool"; item["value"] = (bool)value; }
            else if (p.PropertyType == typeof(int)) { item["kind"] = "int"; item["value"] = (int)value; }
            else
            {
                item["kind"] = "enum";
                item["value"] = value.ToString();
                item["choices"] = new JsonArray(Enum.GetNames(p.PropertyType).Select(n => (JsonNode)n).ToArray());
            }
            list.Add(item);
        }
        return list;
    }

    static JsonArray EventsInfo(UserProfileGT4 profile, Databases db)
    {
        var categories = new JsonArray();
        foreach (var category in db.Events.Categories)
        {
            var events = new JsonArray();
            foreach (var e in category.Events)
            {
                if (e.DbIndex < 0 || e.DbIndex >= RaceRecord.MAX_RECORDS) continue; // not in this region's database
                var unit = profile.RaceRecords.Records[e.DbIndex];
                events.Add(new JsonObject
                {
                    ["index"] = e.DbIndex,
                    ["label"] = e.Label,
                    ["course"] = e.CourseLabel,
                    ["mode"] = e.GameMode,
                    ["type"] = unit.GetEventType().ToString(),
                    ["result"] = unit.GetPermanentResult().ToString(),
                    ["current"] = unit.GetCurrentResult().ToString(),
                    ["license"] = unit.GetUnknownLicenseOrMissionResult().ToString(),
                    ["score"] = unit.ASpecScore,
                });
            }
            categories.Add(new JsonObject { ["name"] = category.Name, ["events"] = events });
        }
        return categories;
    }

    static JsonObject GarageInfo(GarageScratch garage, Databases db)
    {
        var cars = new JsonArray();
        for (var i = 0; i < GarageScratch.MAX_CARS; i++)
        {
            var car = garage.Cars[i];
            if (car == null || !car.IsSlotTaken) continue;
            cars.Add(new JsonObject
            {
                ["slot"] = i,
                ["code"] = car.CarCode.Code,
                ["label"] = db.Cars.GetCarLabelByCode(car.CarCode.Code),
                ["name"] = db.Cars.GetCarNameByCode(car.CarCode.Code),
                ["variation"] = car.VariationIndex,
                ["color"] = db.ColorOf(car.CarCode.Code, (int)car.VariationIndex),
                ["odometer"] = car.Odometer,
                ["has_data"] = car.GarageDataExists,
            });
        }
        return new JsonObject
        {
            ["count"] = garage.GetCarCount(),
            ["max"] = GarageScratch.MAX_CARS,
            ["riding"] = garage.RidingCarIndex,
            ["cars"] = cars,
        };
    }

    /// The fields of a setting sheet the editor's car window shows: part codes (DbCode) as their number, the rest as is.
    static IEnumerable<PropertyInfo> SheetProperties() => typeof(CarEquipments)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.CanRead && p.CanWrite && (p.PropertyType == typeof(DbCode) || p.PropertyType == typeof(byte)
            || p.PropertyType == typeof(ushort) || p.PropertyType == typeof(short)))
        .OrderBy(p => p.MetadataToken);

    static JsonObject CurrentCarInfo(GarageScratch garage, Databases db)
    {
        if (garage.RidingCarIndex < 0 || garage.RidingCarIndex >= GarageScratch.MAX_CARS || garage.CurrentCar == null)
            return null;
        var car = garage.CurrentCar;
        var sheets = new JsonArray();
        foreach (var sheet in car.Sheets)
        {
            var fields = new JsonObject();
            foreach (var p in SheetProperties())
            {
                var value = p.GetValue(sheet);
                fields[p.Name] = value is DbCode code ? code.Code : System.Convert.ToInt32(value);
            }
            sheets.Add(fields);
        }
        int code0 = car.Sheets[0].CarCode.Code;
        return new JsonObject
        {
            ["slot"] = garage.RidingCarIndex,
            ["name"] = db.Cars.GetCarNameByCode(code0),
            ["status"] = new JsonObject
            {
                ["odometer"] = car.Status.Odometer,
                ["engine_life"] = car.Status.EngineLife,
                ["oil_life"] = car.Status.OilLife,
                ["dirtiness"] = car.Status.Dirtiness,
                ["body_life"] = car.Status.BodyLife,
                ["everlasting"] = car.Status.Everlasting,
            },
            ["sheets"] = sheets,
        };
    }

    static JsonObject PresentsInfo(UserProfileGT4 profile, Databases db)
    {
        var cars = new JsonArray();
        foreach (var p in db.PresentCars.Presents)
            cars.Add(new JsonObject { ["index"] = p.Index, ["name"] = p.Name, ["label"] = p.Label, ["unlocked"] = profile.Presents.IsUnlocked(p.Index) });
        var courses = new JsonArray();
        foreach (var p in db.PresentCourses.Presents)
        {
            int index = Present.CourseIndexStart + p.Index;
            courses.Add(new JsonObject { ["index"] = index, ["name"] = p.Name, ["label"] = p.Label, ["unlocked"] = profile.Presents.IsUnlocked(index) });
        }
        return new JsonObject { ["cars"] = cars, ["courses"] = courses };
    }

    static JsonObject UsedCarInfo(UserProfileGT4 profile, Databases db)
    {
        var used = profile.UsedCar;
        var result = new JsonObject { ["week"] = used.Week, ["weeks"] = db.UsedCars.WeeklyLineups.Count };
        if (used.Week < 0 || used.Week >= db.UsedCars.WeeklyLineups.Count)
            return result;
        var lineup = db.UsedCars.WeeklyLineups[used.Week];
        JsonArray Group(List<UsedCarEntry> entries, int start)
        {
            var list = new JsonArray();
            for (var i = 0; i < entries.Count; i++)
                list.Add(new JsonObject
                {
                    ["index"] = start + i,
                    ["label"] = entries[i].CarLabel,
                    ["name"] = db.CarNameByLabel(entries[i].CarLabel),
                    ["soldout"] = used.IsCarSoldout(start + i),
                });
            return list;
        }
        result["eighties"] = Group(lineup._80s, UsedCar._80sCars_StartID);
        result["early_nineties"] = Group(lineup.Early90s, UsedCar.Early90sCars_StartID);
        result["late_nineties"] = Group(lineup.Late90s, UsedCar.Late90sCars_StartID);
        return result;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Writing

    /// Which info keys each change may alter. Everything else must read back as before.
    static readonly Dictionary<string, string[]> Touches = new()
    {
        ["money"] = new[] { "money" },
        ["day"] = new[] { "day", "date", "date_raw" },
        ["profile"] = new[] { "profile", "user_name", "total_prize_money", "total_prize_cars", "aspec_distance_m", "bspec_distance_m" },
        ["options"] = new[] { "options" },
        ["events"] = new[] { "events" },
        ["presents"] = new[] { "presents" },
        ["used_car"] = new[] { "used_car" },
        ["garage"] = new[] { "garage", "cars", "riding_car_index", "current_car" },
        ["current_car"] = new[] { "current_car" },
    };

    static int Apply(string folder, string changesPath, string outFolder)
    {
        var changes = JsonNode.Parse(File.ReadAllText(changesPath)).AsObject();
        foreach (var key in changes.Select(kv => kv.Key))
            if (!Touches.ContainsKey(key))
                throw new ArgumentException($"unknown change '{key}'");

        var original = GT4Save.Load(folder);
        var db = Databases.For(original.Type);
        var before = Info(original, db);

        var save = GT4Save.Load(folder);
        foreach (var (key, value) in changes)
        {
            switch (key)
            {
                case "money": ApplyMoney(save, value); break;
                case "day": ApplyDay(save, value); break;
                case "profile": ApplyProfile(save.GameData.Profile, value.AsObject()); break;
                case "options": ApplyOptions(save.GameData.Option, value.AsObject()); break;
                case "events": ApplyEvents(save.GameData.Profile, value.AsArray()); break;
                case "presents": ApplyPresents(save.GameData.Profile, value.AsObject(), db); break;
                case "used_car": ApplyUsedCar(save.GameData.Profile, value.AsObject(), db); break;
                case "garage": ApplyGarage(save.GameData.Profile.Garage, value.AsObject(), db); break;
                case "current_car": ApplyCurrentCar(save.GameData.Profile.Garage, value.AsObject()); break;
            }
        }
        var expected = Info(save, db);

        Directory.CreateDirectory(outFolder);
        // Files the editor does not own (icon.sys, icon0.ico...) travel unchanged.
        foreach (var file in Directory.GetFiles(folder))
            File.Copy(file, Path.Combine(outFolder, Path.GetFileName(file)), true);
        save.SaveToDirectory(outFolder);

        var reread = Info(GT4Save.Load(outFolder), db);
        var allowed = new HashSet<string>(changes.SelectMany(kv => Touches[kv.Key]));
        foreach (var (key, value) in reread)
        {
            string now = value?.ToJsonString();
            if (now != expected[key]?.ToJsonString())
                return Fail(3, $"'{key}' does not read back as written");
            if (!allowed.Contains(key) && now != before[key]?.ToJsonString())
                return Fail(3, $"'{key}' changed although it was not asked");
        }
        reread["ok"] = true;
        return Print(reread);
    }

    static long Long(JsonNode n, long min, long max, string what)
    {
        long v = n.GetValue<long>();
        if (v < min || v > max) throw new ArgumentException($"{what} must be {min}..{max}");
        return v;
    }

    static void ApplyMoney(GT4Save save, JsonNode value) => save.GarageFile.Money = (ulong)Long(value, 0, 999_999_999, "money");

    static void ApplyDay(GT4Save save, JsonNode value)
    {
        int day = (int)Long(value, 0, Calendar.MAX_EVENTS - 1, "day");
        save.GameData.Profile.Calendar.Date = Calendar.GetOriginDate().AddDays(day);
    }

    static void ApplyProfile(UserProfileGT4 p, JsonObject changes)
    {
        foreach (var (key, v) in changes)
        {
            switch (key)
            {
                case "user_name":
                    string name = v.GetValue<string>();
                    if (name.Length == 0 || name.Length >= UserProfileGT4.MAX_USERNAME_LENGTH || name.Any(c => c < 0x20 || c > 0x7e))
                        throw new ArgumentException($"user_name must be 1..{UserProfileGT4.MAX_USERNAME_LENGTH - 1} plain ASCII characters");
                    p.UserName = name;
                    break;
                case "total_prize_money": p.TotalPrizeMoney = Long(v, 0, 999_999_999_999, key); break;
                case "total_prize_cars": p.TotalPrizeCars = (int)Long(v, 0, 100_000, key); break;
                case "aspec_distance_m": p.TotalASpecDistanceMeters = Long(v, 0, 1_000_000_000_000, key); break;
                case "bspec_distance_m": p.TotalBSpecDistanceMeters = Long(v, 0, 1_000_000_000_000, key); break;
                case "withdrawn_gt3": p.WithdrawnGT3 = v.GetValue<bool>(); break;
                case "withdrawn_gt4p": p.WithdrawnGT4P = v.GetValue<bool>(); break;
                default: throw new ArgumentException($"unknown profile field '{key}'");
            }
        }
    }

    static void ApplyOptions(OptionGT4 option, JsonObject changes)
    {
        var props = OptionProperties().ToDictionary(p => p.Name);
        foreach (var (key, v) in changes)
        {
            if (!props.TryGetValue(key, out var p)) throw new ArgumentException($"unknown option '{key}'");
            if (p.PropertyType == typeof(bool)) p.SetValue(option, v.GetValue<bool>());
            else if (p.PropertyType == typeof(int)) p.SetValue(option, (int)Long(v, int.MinValue, int.MaxValue, key));
            else
            {
                string name = v.GetValue<string>();
                if (!Enum.GetNames(p.PropertyType).Contains(name)) throw new ArgumentException($"option '{key}' has no choice '{name}'");
                p.SetValue(option, Enum.Parse(p.PropertyType, name));
            }
        }
    }

    static T EnumValue<T>(JsonNode v) where T : struct, Enum
    {
        string name = v.GetValue<string>();
        if (!Enum.TryParse(name, false, out T value) || !Enum.IsDefined(value)) throw new ArgumentException($"'{name}' is not a {typeof(T).Name}");
        return value;
    }

    static void ApplyEvents(UserProfileGT4 profile, JsonArray changes)
    {
        foreach (var node in changes)
        {
            var change = node.AsObject();
            int index = (int)Long(change["index"], 0, RaceRecord.MAX_RECORDS - 1, "event index");
            var unit = profile.RaceRecords.Records[index];
            foreach (var (key, v) in change)
            {
                switch (key)
                {
                    case "index": break;
                    case "type": unit.SetEventType(EnumValue<EventType>(v)); break;
                    case "result": unit.SetPermanentResult(EnumValue<Result>(v)); break;
                    case "current": unit.SetCurrentResult(EnumValue<Result>(v)); break;
                    case "license": unit.SetLicenseOrMissionResult(EnumValue<Result>(v)); break;
                    case "score": unit.ASpecScore = (byte)Long(v, 0, 255, "score"); break;
                    default: throw new ArgumentException($"unknown event field '{key}'");
                }
            }
        }
    }

    static void ApplyPresents(UserProfileGT4 profile, JsonObject changes, Databases db)
    {
        var known = new HashSet<int>(db.PresentCars.Presents.Select(p => p.Index)
            .Concat(db.PresentCourses.Presents.Select(p => Present.CourseIndexStart + p.Index)));
        foreach (var (key, v) in changes)
        {
            if (!int.TryParse(key, out int index) || !known.Contains(index)) throw new ArgumentException($"unknown present '{key}'");
            profile.Presents.SetUnlocked(index, v.GetValue<bool>());
        }
    }

    static void ApplyUsedCar(UserProfileGT4 profile, JsonObject changes, Databases db)
    {
        foreach (var (key, v) in changes)
        {
            switch (key)
            {
                case "week": profile.UsedCar.Week = (int)Long(v, 0, db.UsedCars.WeeklyLineups.Count - 1, "week"); break;
                case "soldout":
                    foreach (var (idx, sold) in v.AsObject())
                    {
                        if (!int.TryParse(idx, out int index) || index < 0 || index >= profile.UsedCar.Bits.Length * 8)
                            throw new ArgumentException($"unknown used car '{idx}'");
                        profile.UsedCar.SetUsedCarStatus(index, sold.GetValue<bool>());
                    }
                    break;
                default: throw new ArgumentException($"unknown used_car field '{key}'");
            }
        }
    }

    static void ApplyGarage(GarageScratch garage, JsonObject changes, Databases db)
    {
        // Order: wipe, remove, add, add_all_missing, riding (the same steps the editor's buttons take).
        if (changes["wipe"]?.GetValue<bool>() == true)
        {
            garage.Clear();
            garage.RidingCarIndex = -1;
        }
        if (changes["remove"] is JsonArray remove)
        {
            foreach (var n in remove)
            {
                int slot = (int)Long(n, 0, GarageScratch.MAX_CARS - 1, "slot");
                if (!garage.Cars[slot].IsSlotTaken) throw new ArgumentException($"slot {slot} is empty");
                if (slot == garage.RidingCarIndex) garage.RidingCarIndex = -1;
                garage.Cars[slot].IsSlotTaken = false;
            }
        }
        if (changes["add"] is JsonArray add)
        {
            foreach (var n in add)
            {
                int code = n["code"].GetValue<int>();
                if (!db.Cars.GetAllCarCodes().Contains(code)) throw new ArgumentException($"unknown car {code}");
                int variation = (int)Long(n["variation"] ?? 0, 0, 127, "variation");
                int slot = garage.GetFirstUnusedSlotIndex();
                if (slot == -1) throw new ArgumentException("the garage is full");
                garage.Cars[slot] = new GarageScratchUnit
                {
                    CarCode = new DbCode(code, (int)PartsTypeGT4.GENERIC_CAR),
                    IsSlotTaken = true,
                    Odometer = 0,
                    VariationIndex = (uint)variation,
                };
            }
        }
        if (changes["add_all_missing"]?.GetValue<bool>() == true)
        {
            foreach (int code in db.Cars.GetAllCarCodes())
            {
                if (garage.HasCarCode(code)) continue;
                int slot = garage.GetFirstUnusedSlotIndex();
                if (slot == -1) break;
                garage.Cars[slot] = new GarageScratchUnit { CarCode = new DbCode(code, (int)PartsTypeGT4.GENERIC_CAR), IsSlotTaken = true };
            }
        }
        foreach (var (key, _) in changes)
            if (key is not ("wipe" or "remove" or "add" or "add_all_missing"))
                throw new ArgumentException($"unknown garage field '{key}'");
    }

    static void ApplyCurrentCar(GarageScratch garage, JsonObject changes)
    {
        if (garage.RidingCarIndex < 0 || garage.CurrentCar == null) throw new ArgumentException("no car is being driven");
        var car = garage.CurrentCar;
        foreach (var (key, v) in changes)
        {
            switch (key)
            {
                case "status":
                    foreach (var (field, n) in v.AsObject())
                    {
                        switch (field)
                        {
                            case "odometer": car.Status.Odometer = (uint)Long(n, 0, uint.MaxValue, field); break;
                            case "engine_life": car.Status.EngineLife = Fraction(n, field); break;
                            case "oil_life": car.Status.OilLife = Fraction(n, field); break;
                            case "dirtiness": car.Status.Dirtiness = Fraction(n, field); break;
                            case "body_life": car.Status.BodyLife = Fraction(n, field); break;
                            case "everlasting": car.Status.Everlasting = (byte)Long(n, 0, 255, field); break;
                            default: throw new ArgumentException($"unknown status field '{field}'");
                        }
                    }
                    break;
                case "sheets":
                    var sheets = v.AsArray();
                    if (sheets.Count > car.Sheets.Length) throw new ArgumentException("too many sheets");
                    var props = SheetProperties().ToDictionary(p => p.Name);
                    for (var i = 0; i < sheets.Count; i++)
                    {
                        if (sheets[i] is not JsonObject fields) continue;
                        foreach (var (field, n) in fields)
                        {
                            if (!props.TryGetValue(field, out var p)) throw new ArgumentException($"unknown sheet field '{field}'");
                            var sheet = car.Sheets[i];
                            if (p.PropertyType == typeof(DbCode)) ((DbCode)p.GetValue(sheet)).Code = (int)Long(n, -1, int.MaxValue, field);
                            else if (p.PropertyType == typeof(byte)) p.SetValue(sheet, (byte)Long(n, 0, 255, field));
                            else if (p.PropertyType == typeof(ushort)) p.SetValue(sheet, (ushort)Long(n, 0, ushort.MaxValue, field));
                            else p.SetValue(sheet, (short)Long(n, short.MinValue, short.MaxValue, field));
                        }
                    }
                    break;
                default: throw new ArgumentException($"unknown current_car field '{key}'");
            }
        }
    }

    static float Fraction(JsonNode n, string what)
    {
        double v = n.GetValue<double>();
        if (double.IsNaN(v) || v < 0 || v > 1e9) throw new ArgumentException($"{what} out of range");
        return (float)v;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Region conversion (the editor's "Save to another region")

    static int Convert(string folder, string typeName, string outFolder)
    {
        if (!Enum.TryParse(typeName, out GT4SaveType type) || type == GT4SaveType.Unknown)
            throw new ArgumentException($"unknown save type '{typeName}'");
        var save = GT4Save.Load(folder);
        if (type == save.Type) throw new ArgumentException("the save is already of that type");
        var converted = new GT4Save();
        save.CopyTo(converted);
        converted.ConvertToType(type);
        string dir = Path.Combine(outFolder, converted.GameDataName);
        if (Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any())
            throw new IOException($"{dir} already exists; choose another folder");
        Directory.CreateDirectory(dir);
        foreach (var file in Directory.GetFiles(folder))
        {
            string name = Path.GetFileName(file);
            if (name != save.GameDataName && name != "garage")
                File.Copy(file, Path.Combine(dir, name), true);
        }
        converted.SaveToDirectory(dir);
        var reread = GT4Save.Load(dir);
        return Print(new JsonObject
        {
            ["ok"] = true,
            ["folder"] = dir,
            ["type"] = reread.Type.ToString(),
            ["game_data_name"] = reread.GameDataName,
            ["money"] = reread.GarageFile.Money,
            ["cars"] = reread.GameData.Profile.Garage.GetCarCount(),
        });
    }
}

/// The editor's databases for one save type, from Resources beside the executable.
sealed class Databases
{
    public GT4Database Cars = new();
    public EventDatabase Events = new();
    public PresentCarDatabase PresentCars = new();
    public PresentCourseDatabase PresentCourses = new();
    public UsedCarDatabase UsedCars = new();
    readonly Dictionary<string, string> namesByLabel = new();

    static string Resource(params string[] parts) => Path.Combine(new[] { AppContext.BaseDirectory, "Resources" }.Concat(parts).ToArray());

    public static Databases For(GT4SaveType type)
    {
        var (lineup, sqlite) = type switch
        {
            GT4SaveType.GT4_EU => ("GT4_EU_UCD.txt", "GT4_EU2560.sqlite"),
            GT4SaveType.GT4_US => ("GT4_US_UCD.txt", "GT4_US2560.sqlite"),
            GT4SaveType.GT4O_JP => ("GT4_JP_UCD.txt", "GT4_JP2560.sqlite"),
            GT4SaveType.GT4_KR => ("GT4_KR_UCD.txt", "GT4_KR2560.sqlite"),
            GT4SaveType.GT4O_US => ("GT4_US_UCD.txt", "GT4_PREMIUM_US2560.sqlite"),
            GT4SaveType.GT4_JP => ("GT4_JP_UCD.txt", "GT4_PREMIUM_JP2560.sqlite"),
            _ => throw new ArgumentException($"no database for save type {type}"),
        };
        var db = new Databases();
        // Read-only and immutable: the editor never writes its databases.
        if (!db.Cars.CreateConnection(Resource("Databases", sqlite)))
        {
            // CreateConnection swallows the reason: open it again to report it.
            using var probe = new System.Data.SQLite.SQLiteConnection($"Data Source={Resource("Databases", sqlite)};Version=3;New=False;Read Only=True;");
            probe.Open();
            throw new InvalidOperationException($"cannot read {sqlite}: {db.Cars.LastError}");
        }
        db.Events.Load(Resource("EventList.txt"));
        db.Events.LoadEventIndices(type, db.Cars);
        db.PresentCars.Load(Resource("PresentCarList.txt"));
        db.PresentCourses.Load(Resource("PresentCourseList.txt"));
        db.UsedCars.LoadList(Resource("UsedCarLineups", lineup));
        var reader = db.Cars.ExecuteQuery("SELECT g.Label, cn.Name FROM GENERIC_CAR g JOIN CAR_NAME_american cn ON g.RowId = cn.RowId");
        while (reader.Read())
            db.namesByLabel.TryAdd(reader.GetString(0), reader.GetString(1));
        return db;
    }

    public string CarNameByLabel(string label) => namesByLabel.TryGetValue(label, out var name) ? name : label;

    /// The variation's colour chip as #rrggbb, or null.
    public string ColorOf(int code, int variation)
    {
        uint? rgb = Cars.GetVariationRGBOfCarLabel(Cars.GetCarLabelByCode(code), variation);
        if (rgb is not uint c) return null;
        return $"#{c & 0xff:x2}{(c >> 8) & 0xff:x2}{(c >> 16) & 0xff:x2}";
    }

    /// Every car of the database with its colours, for the add-car picker.
    public JsonArray Catalog()
    {
        var list = new JsonArray();
        var reader = Cars.ExecuteQuery("SELECT g.RowId, g.Label, cn.Name FROM GENERIC_CAR g JOIN CAR_NAME_american cn ON g.RowId = cn.RowId ORDER BY cn.Name");
        while (reader.Read())
        {
            string label = reader.GetString(1);
            var variations = new JsonArray();
            foreach (var (name, rgb) in Cars.GetVariationNameAndRGBOfCar(label))
                variations.Add(new JsonObject { ["name"] = name, ["color"] = $"#{rgb & 0xff:x2}{(rgb >> 8) & 0xff:x2}{(rgb >> 16) & 0xff:x2}" });
            list.Add(new JsonObject { ["code"] = reader.GetInt32(0), ["label"] = label, ["name"] = reader.GetString(2), ["variations"] = variations });
        }
        return list;
    }
}
