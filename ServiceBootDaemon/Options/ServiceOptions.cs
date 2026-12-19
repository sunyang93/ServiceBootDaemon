namespace ServiceBootDaemon.Options
{
    public sealed class ServiceOptions
    {
        public const string SectionName = "Service";

        /// <summary>
        /// 压缩包解压目录。相对路径基于应用内容根目录（项目目录/发布目录），
        /// 默认 "Service/Version"；也可以配置为绝对路径。
        /// </summary>
        public string Directory { get; set; } = "Service/Version";
    }
}
