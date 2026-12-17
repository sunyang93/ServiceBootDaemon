using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Vanara.PInvoke;
using static Vanara.PInvoke.AdvApi32;

namespace ServiceManagement.Windows;

/// <summary>
/// Uses the LSA APIs from Vanara.PInvoke.Security to grant the
/// "Log on as a service" right (SeServiceLogonRight) to a service account.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsAccountHelper
{
    private const string SeServiceLogonRight = "SeServiceLogonRight";

    public static void GrantLogonAsServiceRight(string account)
    {
        if (!AdvApi32.LookupAccountName(
                null!,
                account,
                out SafePSID? sid,
                out _,
                out _) || sid is null)
        {
            throw new Win32Exception(
                Marshal.GetLastWin32Error(),
                $"无法解析账户 '{account}'，请确认账户名正确（例如 '.\\svcuser' 或 'DOMAIN\\svcuser'）。");
        }

        using (sid)
        using (SafeLSA_HANDLE policy = AdvApi32.LsaOpenPolicy(
                   LsaPolicyRights.POLICY_CREATE_ACCOUNT | LsaPolicyRights.POLICY_LOOKUP_NAMES,
                   null!))
        {
            if (policy.IsInvalid)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法打开本地安全策略（需要管理员权限）。");
            }

            NTStatus status = AdvApi32.LsaAddAccountRights(policy, sid, [SeServiceLogonRight]);
            if (status.Failed)
            {
                throw new ServiceManagerException(
                    $"无法为账户 '{account}' 授予“作为服务登录”权限（{status}）。");
            }
        }
    }
}
