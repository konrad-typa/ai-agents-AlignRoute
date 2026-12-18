using System.Text.Json;

namespace A2UI.HelloWorld;

public static class A2uiValidator
{
    public const string ExpectedVersion = "1.0";
    public const string ExpectedSurfaceId = "hello";
    public const string ExpectedCatalogId = "https://a2ui.org/specification/v1_0/catalogs/basic/catalog.json";

    private static readonly HashSet<string> AllowedComponents = new(StringComparer.Ordinal)
    {
        "Column",
        "Row",
        "Text",
        "TextField",
        "CheckBox",
        "Button",
        "DateTimeInput"
    };

    private static readonly HashSet<string> AllowedActions = new(StringComparer.Ordinal)
    {
        "submitForm"
    };

    private static readonly HashSet<string> AllowedTextFieldVariants = new(StringComparer.Ordinal)
    {
        "shortText",
        "longText",
        "number",
        "obscured"
    };

    public static IReadOnlyList<string> Validate(JsonElement messages)
    {
        var errors = new List<string>();

        if (messages.ValueKind != JsonValueKind.Array || messages.GetArrayLength() == 0)
        {
            errors.Add("Oczekiwano niepustej tablicy komunikatów A2UI.");
            return errors;
        }

        var hasCreateSurface = false;
        var hasUpdateComponents = false;
        var componentIds = new HashSet<string>(StringComparer.Ordinal);
        var referencedIds = new List<(string SourceId, string TargetId)>();

        var index = 0;
        foreach (var msg in messages.EnumerateArray())
        {
            var prefix = $"messages[{index}]";
            index++;

            if (msg.ValueKind != JsonValueKind.Object)
            {
                errors.Add($"{prefix}: komunikat musi być obiektem JSON.");
                continue;
            }

            if (ContainsForbiddenCall(msg))
            {
                errors.Add($"{prefix}: wykryto niedozwolone wywołanie @call.");
            }

            if (!msg.TryGetProperty("version", out var version) ||
                version.ValueKind != JsonValueKind.String ||
                version.GetString() != ExpectedVersion)
            {
                errors.Add($"{prefix}: wymagana wersja protokołu \"{ExpectedVersion}\".");
            }

            var hasCreate = msg.TryGetProperty("createSurface", out var createSurface);
            var hasComponents = msg.TryGetProperty("updateComponents", out var updateComponents);
            var hasData = msg.TryGetProperty("updateDataModel", out var updateDataModel);

            var opCount = (hasCreate ? 1 : 0) + (hasComponents ? 1 : 0) + (hasData ? 1 : 0);
            if (opCount != 1)
            {
                errors.Add($"{prefix}: komunikat musi zawierać dokładnie jedną operację (createSurface, updateComponents lub updateDataModel).");
                continue;
            }

            if (hasCreate)
            {
                hasCreateSurface = true;
                ValidateCreateSurface(createSurface, prefix, errors);
            }
            else if (hasComponents)
            {
                hasUpdateComponents = true;
                ValidateUpdateComponents(updateComponents, prefix, componentIds, referencedIds, errors);
            }
            else if (hasData)
            {
                ValidateUpdateDataModel(updateDataModel, prefix, errors);
            }
        }

        if (!hasCreateSurface)
            errors.Add("Brak komunikatu createSurface.");

        if (!hasUpdateComponents)
            errors.Add("Brak komunikatu updateComponents.");

        if (hasUpdateComponents && !componentIds.Contains("root"))
            errors.Add("Brak komponentu głównego o identyfikatorze \"root\".");

        foreach (var (sourceId, targetId) in referencedIds)
        {
            if (!componentIds.Contains(targetId))
            {
                errors.Add($"Komponent \"{sourceId}\" odwołuje się do nieistniejącego komponentu \"{targetId}\".");
            }
        }

        return errors;
    }

    private static void ValidateCreateSurface(JsonElement createSurface, string prefix, List<string> errors)
    {
        if (createSurface.ValueKind != JsonValueKind.Object)
        {
            errors.Add($"{prefix}.createSurface: musi być obiektem.");
            return;
        }

        if (!createSurface.TryGetProperty("surfaceId", out var surfaceId) ||
            surfaceId.ValueKind != JsonValueKind.String ||
            surfaceId.GetString() != ExpectedSurfaceId)
        {
            errors.Add($"{prefix}.createSurface.surfaceId: wymagana wartość \"{ExpectedSurfaceId}\".");
        }

        if (!createSurface.TryGetProperty("catalogId", out var catalogId) ||
            catalogId.ValueKind != JsonValueKind.String ||
            catalogId.GetString() != ExpectedCatalogId)
        {
            errors.Add($"{prefix}.createSurface.catalogId: wymagany katalog \"{ExpectedCatalogId}\".");
        }
    }

    private static void ValidateUpdateComponents(
        JsonElement updateComponents,
        string prefix,
        HashSet<string> componentIds,
        List<(string SourceId, string TargetId)> referencedIds,
        List<string> errors)
    {
        if (updateComponents.ValueKind != JsonValueKind.Object)
        {
            errors.Add($"{prefix}.updateComponents: musi być obiektem.");
            return;
        }

        if (!updateComponents.TryGetProperty("surfaceId", out var surfaceId) ||
            surfaceId.ValueKind != JsonValueKind.String ||
            surfaceId.GetString() != ExpectedSurfaceId)
        {
            errors.Add($"{prefix}.updateComponents.surfaceId: wymagana wartość \"{ExpectedSurfaceId}\".");
        }

        if (!updateComponents.TryGetProperty("components", out var components) ||
            components.ValueKind != JsonValueKind.Array ||
            components.GetArrayLength() == 0)
        {
            errors.Add($"{prefix}.updateComponents.components: wymagana niepusta tablica komponentów.");
            return;
        }

        var compIdx = 0;
        foreach (var comp in components.EnumerateArray())
        {
            var compPrefix = $"{prefix}.updateComponents.components[{compIdx}]";
            compIdx++;

            if (comp.ValueKind != JsonValueKind.Object)
            {
                errors.Add($"{compPrefix}: komponent musi być obiektem.");
                continue;
            }

            if (!comp.TryGetProperty("id", out var idProp) ||
                idProp.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(idProp.GetString()))
            {
                errors.Add($"{compPrefix}: wymagany niepusty identyfikator \"id\".");
                continue;
            }

            var id = idProp.GetString()!;
            if (!componentIds.Add(id))
            {
                errors.Add($"{compPrefix}: zduplikowany identyfikator komponentu \"{id}\".");
            }

            if (!comp.TryGetProperty("component", out var typeProp) ||
                typeProp.ValueKind != JsonValueKind.String ||
                !AllowedComponents.Contains(typeProp.GetString()!))
            {
                var found = typeProp.ValueKind == JsonValueKind.String ? typeProp.GetString() : typeProp.ValueKind.ToString();
                errors.Add($"{compPrefix} ({id}): niedozwolony typ komponentu \"{found}\".");
                continue;
            }

            var type = typeProp.GetString()!;

            if (comp.TryGetProperty("children", out var children))
            {
                if (children.ValueKind != JsonValueKind.Array)
                {
                    errors.Add($"{compPrefix} ({id}): \"children\" musi być tablicą identyfikatorów.");
                }
                else
                {
                    foreach (var child in children.EnumerateArray())
                    {
                        if (child.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(child.GetString()))
                            errors.Add($"{compPrefix} ({id}): element \"children\" musi być niepustym napisem.");
                        else
                            referencedIds.Add((id, child.GetString()!));
                    }
                }
            }

            if (comp.TryGetProperty("child", out var singleChild))
            {
                if (singleChild.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(singleChild.GetString()))
                    errors.Add($"{compPrefix} ({id}): \"child\" musi być niepustym napisem.");
                else
                    referencedIds.Add((id, singleChild.GetString()!));
            }

            if (type == "TextField" && comp.TryGetProperty("variant", out var variantProp))
            {
                if (variantProp.ValueKind != JsonValueKind.String ||
                    !AllowedTextFieldVariants.Contains(variantProp.GetString()!))
                {
                    var foundVariant = variantProp.ValueKind == JsonValueKind.String
                        ? variantProp.GetString()
                        : variantProp.ValueKind.ToString();
                    errors.Add($"{compPrefix} ({id}): niedozwolony variant TextField \"{foundVariant}\" (dozwolone: shortText, longText, number, obscured).");
                }
            }

            if (type == "Button" && comp.TryGetProperty("action", out var action))
            {
                if (action.ValueKind != JsonValueKind.Object ||
                    !action.TryGetProperty("event", out var evt) ||
                    evt.ValueKind != JsonValueKind.Object ||
                    !evt.TryGetProperty("name", out var evtName) ||
                    evtName.ValueKind != JsonValueKind.String ||
                    !AllowedActions.Contains(evtName.GetString()!))
                {
                    errors.Add($"{compPrefix} ({id}): przycisk musi używać dozwolonej akcji (submitForm).");
                }
            }
        }
    }

    private static void ValidateUpdateDataModel(JsonElement updateDataModel, string prefix, List<string> errors)
    {
        if (updateDataModel.ValueKind != JsonValueKind.Object)
        {
            errors.Add($"{prefix}.updateDataModel: musi być obiektem.");
            return;
        }

        if (!updateDataModel.TryGetProperty("surfaceId", out var surfaceId) ||
            surfaceId.ValueKind != JsonValueKind.String ||
            surfaceId.GetString() != ExpectedSurfaceId)
        {
            errors.Add($"{prefix}.updateDataModel.surfaceId: wymagana wartość \"{ExpectedSurfaceId}\".");
        }

        if (updateDataModel.TryGetProperty("path", out var path))
        {
            if (path.ValueKind != JsonValueKind.String || !path.GetString()!.StartsWith('/'))
            {
                errors.Add($"{prefix}.updateDataModel.path: ścieżka musi zaczynać się od '/'.");
            }
        }
    }

    private static bool ContainsForbiddenCall(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    if (string.Equals(prop.Name, "@call", StringComparison.Ordinal))
                        return true;
                    if (ContainsForbiddenCall(prop.Value))
                        return true;
                }
                return false;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (ContainsForbiddenCall(item))
                        return true;
                }
                return false;
            default:
                return false;
        }
    }
}
