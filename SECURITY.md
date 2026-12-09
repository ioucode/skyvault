# Security Policy

## Reporting a Vulnerability

如果你在 SkyVault 客户端或自建服务端中发现安全漏洞（尤其是认证、端到端加密、存储凭据保护或服务端 API 权限问题），请**不要**直接在公开 Issue 中披露利用细节。

请通过以下方式私下报告：
- 使用 GitHub 的 [Private Vulnerability Reporting](https://github.com/ioucode/skyvault/security/advisories/new) 提交安全公告。

请在报告中尽量包含：
1. 受影响的组件与版本（客户端版本或服务端镜像 digest / tag）；
2. 复现步骤或概念验证；
3. 潜在影响评估。

## Security Architecture Highlights

- **本地凭据加密**：Windows 客户端使用当前用户作用域的 Windows DPAPI 加密保存 WebDAV 密码、S3 Secret Key、会话 Token 与 DataKey。
- **零知识设计**：密码模式下，服务端仅存储客户端派生 `authKey` 的 Argon2id 哈希，无法解密用户配置与加密存档。
- **完整性校验**：所有云端对象按 SHA-256 内容寻址，下载后强制校验哈希；客户端更新包需同时通过大小与 SHA-256 校验，新版本 90 秒内未正常启动则自动回滚。
