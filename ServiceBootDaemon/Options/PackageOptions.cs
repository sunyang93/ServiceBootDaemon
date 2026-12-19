namespace ServiceBootDaemon.Options
{
    public sealed class PackageOptions
    {
        public const string SectionName = "Package";

        /// <summary>
        /// 下载文件的本地保存目录。相对路径基于应用内容根目录（项目目录/发布目录），
        /// 默认 "Package/Version"；也可以配置为绝对路径。
        /// </summary>
        public string Directory { get; set; } = "Package/Version";
    }
}
