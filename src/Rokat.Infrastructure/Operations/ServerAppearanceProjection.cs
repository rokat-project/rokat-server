using System.Linq.Expressions;
using Rokat.Application.Operations;
using Rokat.Domain.Operations;

namespace Rokat.Infrastructure.Operations;

/// <summary>Shares appearance fields between SQL projections and committed settings without loading image bodies.</summary>
internal static class ServerAppearanceProjection
{
    internal static readonly Expression<Func<ServerSettings, ServerAppearanceRecord>> Record = settings =>
        new ServerAppearanceRecord(settings.AppearanceVersion, settings.LightAccentColor,
            settings.DarkAccentColor, settings.AppearanceDescription, settings.ServerRules,
            settings.BannerImage != null,
            settings.BannerImage != null
                ? new ProfileCropDto(settings.BannerCropX, settings.BannerCropY, settings.BannerCropScale)
                : null,
            settings.CoverImage != null,
            settings.CoverImage != null
                ? new ProfileCropDto(settings.CoverCropX, settings.CoverCropY, settings.CoverCropScale)
                : null, settings.CoverColor);

    internal static readonly Func<ServerSettings, ServerAppearanceRecord> Map = Record.Compile();

    internal static Expression<Func<ServerSettings, TResult>> Compose<TResult>(
        Expression<Func<ServerSettings, ServerAppearanceRecord, TResult>> projection)
    {
        var appearance = new ReplaceParameter(Record.Parameters[0], projection.Parameters[0]).Visit(Record.Body);
        var body = new ReplaceParameter(projection.Parameters[1], appearance).Visit(projection.Body);
        return Expression.Lambda<Func<ServerSettings, TResult>>(body, projection.Parameters[0]);
    }

    /// <summary>Inlines scalar members so EF can translate the complete projection and prune binary columns.</summary>
    private sealed class ReplaceParameter(ParameterExpression parameter, Expression value) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node)
        {
            return node == parameter ? value : node;
        }
    }
}
