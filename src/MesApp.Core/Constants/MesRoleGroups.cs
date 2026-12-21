using System.Security.Claims;

namespace MesApp.Core.Constants;

/// <summary>
/// エンドポイント用のロールグループ（Spec.md 7.4：RBACはAPI側で一元判定）。
/// APIの<c>[Authorize(Roles = ...)]</c>と画面の<c>&lt;AuthorizeView Roles="..."&gt;</c>で同じ定義を使うためCoreに置く
/// （別々に書くと、片方だけ直したときに画面と実際の権限がずれる）。
/// <para>参照系は認証済みユーザー全員に開放し、更新系のみロールで絞る。</para>
/// <para>
/// 例外として、<b>異常や使用実績の記録は絞らない</b>（設備稼働報告・治工具使用実績・保全依頼・不適合報告）。
/// 気づいた人がその場で上げられることを優先する。絞ると報告が落ち、記録が残らないほうが害が大きい。
/// </para>
/// </summary>
public static class MesRoleGroups
{
    /// <summary>マスタ更新（マスタ管理は生産管理担当者とシステム管理者）</summary>
    public const string MasterWrite = $"{MesRoles.SystemAdmin},{MesRoles.ProductionManager}";

    /// <summary>製造指図の発行・変更・展開・差立・承認（Spec.md 3.9：単段階承認）</summary>
    public const string ProductionManage = $"{MesRoles.SystemAdmin},{MesRoles.ProductionManager}";

    /// <summary>
    /// 製造実行の記録（着手・段取り・チェックリスト・部材投入・実績報告・製造条件データ・作業時間）。
    /// 現場作業者ロールの定義そのもの（<see cref="MesRoles.Operator"/>）であり、
    /// 品質・保全・物流の担当者が製造実績を報告できる状態は監査上説明できない（Spec.md 7.4）
    /// </summary>
    public const string ShopFloorRecord =
        $"{MesRoles.SystemAdmin},{MesRoles.ProductionManager},{MesRoles.Operator}";

    /// <summary>ユーザー・スキル資格の管理（システム管理者専用）</summary>
    public const string UserAdmin = MesRoles.SystemAdmin;

    /// <summary>在庫・物流オペレーション（受入・在庫操作・出庫/払出・出荷・棚卸）</summary>
    public const string InventoryManage =
        $"{MesRoles.SystemAdmin},{MesRoles.ProductionManager},{MesRoles.Logistics}";

    /// <summary>
    /// しきい値を超えた在庫調整・棚卸差異の承認（docs-dev/InventoryApprovalTasks.md 決定事項5）。
    /// 申請するのは主に物流担当者なので、承認できるロールから物流担当者を外す
    /// </summary>
    public const string InventoryApprove = $"{MesRoles.SystemAdmin},{MesRoles.ProductionManager}";

    /// <summary>品質管理（検査指示・実績・判定・承認、不適合対応指示・承認）</summary>
    public const string QualityManage = $"{MesRoles.SystemAdmin},{MesRoles.QualityControl}";

    /// <summary>品質保証（出荷判定・判定承認）</summary>
    public const string QaManage = $"{MesRoles.SystemAdmin},{MesRoles.QualityAssurance}";

    /// <summary>設備保全（保全手順書・計画・指示・実績、治工具メンテナンス）</summary>
    public const string MaintenanceManage = $"{MesRoles.SystemAdmin},{MesRoles.Maintenance}";

    /// <summary>
    /// ロールグループに属するか。属性（<c>[Authorize(Roles = ...)]</c>）で表せず、
    /// アクションの中で条件分岐する場合（種別ごとに必要権限が変わるマスタCSV取込など）に使う。
    /// ロールの組み合わせをコントローラへ直書きしないための入口。
    /// </summary>
    public static bool IsInGroup(ClaimsPrincipal user, string roleGroup) =>
        roleGroup.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(user.IsInRole);
}
