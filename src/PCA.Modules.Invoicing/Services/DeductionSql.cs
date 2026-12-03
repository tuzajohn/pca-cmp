namespace PCA.Modules.Invoicing.Services;

/// <summary>
/// SQL fragments over the HCM <c>deductions</c> table (aliased <c>d</c>) shared by the
/// CRB reports, so DED and the reservation columns agree on what each status means.
/// </summary>
public static class DeductionSql
{
    /// <summary>The amount a deduction row counts for: the larger of rep_amount and installmentamount.</summary>
    public const string Amount =
        "CASE WHEN d.rep_amount > d.installmentamount THEN d.rep_amount ELSE d.installmentamount END";

    /// <summary>
    /// A deduction actually being taken from pay. DED sums only these: reservations
    /// are not deductions yet and have their own STANBIC / OTHER_RES columns.
    /// </summary>
    public const string TakenUp =
        "(d.status = 'takenup' AND d.isactive = 'Y')";

    /// <summary>A live reservation: pending approval, no rep status yet, or a bank reservation.</summary>
    public const string Reserved = @"(
                      (d.status = 'reserved' AND d.rep_status = 'Pending_approval' AND d.isactive = 'Y')
                      OR (d.status = 'reserved' AND (d.rep_status = '0' OR d.rep_status IS NULL OR d.rep_status = ''))
                      OR (d.status = 'reserved' AND d.is_bank_res = 'Y')
                  )";

    /// <summary>Inactive deductions never count, whatever their status.</summary>
    public const string NotInactive = "COALESCE(d.isactive, '') <> 'N'";
}
