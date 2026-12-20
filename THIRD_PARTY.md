# 第三方依赖

本项目的 [MITNC-1.0 许可](LICENSE)仅覆盖项目有权授权的原创代码、文档和模拟样例。此前的 [MIT 授权](LICENSE-MIT)保持有效。以下组件由包管理器或运行环境提供，保留各自许可。本仓库未捆绑这些组件的源码、二进制、镜像或字体。

| 组件 | 用途 | 许可及上游 |
| --- | --- | --- |
| Npgsql 10.0.4 | PostgreSQL 驱动 | [PostgreSQL License](https://www.nuget.org/packages/Npgsql/10.0.4)，© 2025 The Npgsql Development Team |
| Microsoft.Extensions.Logging.Abstractions 10.0.0 | 日志接口，间接依赖 | [MIT](https://www.nuget.org/packages/Microsoft.Extensions.Logging.Abstractions/10.0.0)，© Microsoft Corporation |
| Microsoft.Extensions.DependencyInjection.Abstractions 10.0.0 | 依赖注入接口，间接依赖 | [MIT](https://www.nuget.org/packages/Microsoft.Extensions.DependencyInjection.Abstractions/10.0.0)，© Microsoft Corporation |

编译和运行使用 [.NET / ASP.NET Core](https://github.com/dotnet/aspnetcore) 与 [PostgreSQL 17](https://www.postgresql.org/about/licence/)。可选的 Windows 启动脚本使用 Docker Compose 拉取 [postgres 官方镜像](https://hub.docker.com/_/postgres)。浏览器测试使用 [Playwright for Python](https://github.com/microsoft/playwright-python) 和 Chromium。请遵守各运行环境与工具的许可，重新分发编译产物时另行保留相应声明。

前端使用项目内 HTML、CSS、JavaScript 和 SVG，无外部脚本或图表库。样例中的 .invalid 地址为保留占位域名。真实榜单、角色池、模型目录、原图和公告等资料不随本项目分发，也没有因本项目采用 MIT 获得授权。
