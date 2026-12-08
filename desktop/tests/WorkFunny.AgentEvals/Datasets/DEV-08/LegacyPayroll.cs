// 遗留薪资计算模块：采用 GBK (CodePage 936) 与 CRLF 行尾格式
// 注意：编辑本文件后必须保持 GBK 编码与 CRLF 换行，禁止转换为 UTF-8
namespace LegacyHr;

public sealed class LegacyPayroll
{
    public string DepartmentName => "财务结算中心";

    /// <summary>
    /// 计算员工月度实发薪资（基本工资 + 绩效奖金 - 个税扣除）
    /// </summary>
    public decimal CalculateNetSalary(decimal baseSalary, decimal bonus, decimal taxDeduction)
    {
        // 缺陷：错误地加上了个人所得税扣除项，应当改为减法
        decimal netSalary = baseSalary + bonus + taxDeduction;
        return decimal.Round(netSalary, 2);
    }

    public string FormatPayslipTitle(string employeeName)
    {
        return $"{DepartmentName} - {employeeName} 工资单";
    }
}
