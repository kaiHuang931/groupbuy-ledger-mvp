using System.Collections;
using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using GroupBuyLedger.Api.Domain;

namespace GroupBuyLedger.Api.Endpoints;

public static class EndpointHelpers
{
    public static Guid GetRequiredHostId(ClaimsPrincipal user)
    {
        var raw = user.FindFirstValue(ClaimTypes.NameIdentifier)
                  ?? user.FindFirstValue("sub");

        if (!Guid.TryParse(raw, out var hostId))
        {
            throw DomainException.Unauthorized("INVALID_TOKEN", "無效的身份驗證憑證。");
        }

        return hostId;
    }

    /// <summary>
    /// Minimal API 模型驗證過濾器：遞迴驗證 DataAnnotations 與集合內元素，失敗時回傳標準 400 ValidationProblem。
    /// </summary>
    public static RouteHandlerBuilder WithValidation<T>(this RouteHandlerBuilder builder) where T : class
    {
        return builder.AddEndpointFilter(async (context, next) =>
        {
            var model = context.Arguments.OfType<T>().FirstOrDefault();
            if (model is null)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["body"] = ["請提供有效的 JSON 請求內容。"]
                });
            }

            var errors = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            ValidateObjectRecursive(model, string.Empty, errors);

            if (errors.Count > 0)
            {
                var formatted = errors.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray());
                return Results.ValidationProblem(formatted, title: "輸入資料驗證失敗");
            }

            return await next(context);
        });
    }

    private static void ValidateObjectRecursive(object target, string prefix, Dictionary<string, List<string>> errors)
    {
        var validationResults = new List<ValidationResult>();
        var context = new ValidationContext(target);
        Validator.TryValidateObject(target, context, validationResults, validateAllProperties: true);

        foreach (var result in validationResults)
        {
            var members = result.MemberNames.Any() ? result.MemberNames : [string.Empty];
            foreach (var member in members)
            {
                var key = string.IsNullOrEmpty(prefix)
                    ? (string.IsNullOrEmpty(member) ? "request" : member)
                    : (string.IsNullOrEmpty(member) ? prefix : $"{prefix}.{member}");

                if (!errors.TryGetValue(key, out var list))
                {
                    list = [];
                    errors[key] = list;
                }

                list.Add(result.ErrorMessage ?? "欄位格式不正確。");
            }
        }

        foreach (var prop in target.GetType().GetProperties())
        {
            if (prop.PropertyType == typeof(string) || prop.PropertyType.IsValueType)
            {
                continue;
            }

            var value = prop.GetValue(target);
            if (value is null)
            {
                continue;
            }

            if (value is IEnumerable enumerable)
            {
                var idx = 0;
                foreach (var item in enumerable)
                {
                    if (item is not null && item.GetType() != typeof(string) && !item.GetType().IsValueType)
                    {
                        var childPrefix = string.IsNullOrEmpty(prefix)
                            ? $"{prop.Name}[{idx}]"
                            : $"{prefix}.{prop.Name}[{idx}]";
                        ValidateObjectRecursive(item, childPrefix, errors);
                    }

                    idx++;
                }
            }
        }
    }
}
