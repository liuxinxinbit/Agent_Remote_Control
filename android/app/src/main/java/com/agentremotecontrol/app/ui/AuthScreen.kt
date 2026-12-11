package com.agentremotecontrol.app.ui

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.CheckCircle
import androidx.compose.material.icons.filled.ErrorOutline
import androidx.compose.material.icons.filled.History
import androidx.compose.material.icons.filled.Lock
import androidx.compose.material.icons.filled.Security
import androidx.compose.material.icons.filled.Visibility
import androidx.compose.material.icons.filled.VisibilityOff
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.SnackbarHost
import androidx.compose.material3.SnackbarHostState
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.text.input.VisualTransformation
import androidx.compose.ui.unit.dp
import com.agentremotecontrol.app.BuildConfig
import com.agentremotecontrol.app.ui.theme.StatusColors

@Composable
fun AuthScreen(
    state: MainUiState,
    snackbarHostState: SnackbarHostState,
    onSelectMode: (AuthMode) -> Unit,
    onServerUrlChange: (String) -> Unit,
    onUsernameChange: (String) -> Unit,
    onPasswordChange: (String) -> Unit,
    onDeviceNameChange: (String) -> Unit,
    onCheckHealth: () -> Unit,
    onSubmitAuth: () -> Unit,
    onDismissLegacy: () -> Unit
) {
    var passwordVisible by remember { mutableStateOf(false) }
    val isRegister = state.authMode == AuthMode.REGISTER

    Scaffold(
        snackbarHost = { SnackbarHost(hostState = snackbarHostState) }
    ) { innerPadding ->
        Column(
            modifier = Modifier
                .fillMaxSize()
                .padding(innerPadding)
                .verticalScroll(rememberScrollState())
                .padding(20.dp),
            verticalArrangement = Arrangement.spacedBy(14.dp)
        ) {
            Spacer(modifier = Modifier.height(6.dp))

            Row(verticalAlignment = Alignment.CenterVertically) {
                Icon(
                    imageVector = Icons.Default.Security,
                    contentDescription = null,
                    tint = MaterialTheme.colorScheme.primary,
                    modifier = Modifier.size(32.dp)
                )
                Spacer(modifier = Modifier.width(10.dp))
                Column {
                    Text(
                        text = "Agent 远程控制",
                        style = MaterialTheme.typography.headlineSmall,
                        fontWeight = FontWeight.Bold
                    )
                    Text(
                        text = "登录后管理我的电脑，凭据由 Android Keystore 加密保存",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                }
            }

            if (state.legacyCredential != null) {
                BannerCard(
                    icon = Icons.Default.History,
                    title = "检测到旧版手机凭据",
                    message = "登录或注册到 ${state.legacyCredential.serverUrl} 后，将自动通过服务器迁移接口恢复原电脑归属。",
                    containerColor = StatusColors.WarningContainer,
                    contentColor = StatusColors.Warning,
                    actionLabel = "忽略",
                    onAction = onDismissLegacy
                )
            }

            Card(
                colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surface),
                modifier = Modifier.fillMaxWidth()
            ) {
                Column(
                    modifier = Modifier
                        .fillMaxWidth()
                        .padding(16.dp),
                    verticalArrangement = Arrangement.spacedBy(12.dp)
                ) {
                    // Mode switcher: Login / Register on one screen
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.spacedBy(8.dp)
                    ) {
                        AuthMode.entries.forEach { mode ->
                            val selected = state.authMode == mode
                            if (selected) {
                                Button(
                                    onClick = { onSelectMode(mode) },
                                    enabled = !state.isSubmittingAuth,
                                    modifier = Modifier
                                        .weight(1f)
                                        .height(42.dp)
                                ) {
                                    Text(mode.label)
                                }
                            } else {
                                FilledTonalButton(
                                    onClick = { onSelectMode(mode) },
                                    enabled = !state.isSubmittingAuth,
                                    modifier = Modifier
                                        .weight(1f)
                                        .height(42.dp)
                                ) {
                                    Text(mode.label)
                                }
                            }
                        }
                    }

                    OutlinedTextField(
                        value = state.authServerUrl,
                        onValueChange = onServerUrlChange,
                        label = { Text("服务器地址") },
                        placeholder = {
                            Text(if (BuildConfig.ALLOW_CLEARTEXT_HTTP) "http://10.0.2.2:5080 或 https://..." else "https://arc.example.com")
                        },
                        singleLine = true,
                        enabled = !state.isSubmittingAuth,
                        keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Uri),
                        modifier = Modifier.fillMaxWidth()
                    )

                    OutlinedTextField(
                        value = state.authUsername,
                        onValueChange = onUsernameChange,
                        label = { Text("用户名") },
                        placeholder = { Text("3-32 位可见 ASCII 字符") },
                        singleLine = true,
                        enabled = !state.isSubmittingAuth,
                        modifier = Modifier.fillMaxWidth()
                    )

                    OutlinedTextField(
                        value = state.authPassword,
                        onValueChange = onPasswordChange,
                        label = { Text("密码") },
                        placeholder = { Text("8-128 位字符") },
                        singleLine = true,
                        enabled = !state.isSubmittingAuth,
                        visualTransformation = if (passwordVisible) VisualTransformation.None else PasswordVisualTransformation(),
                        keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Password),
                        trailingIcon = {
                            IconButton(onClick = { passwordVisible = !passwordVisible }) {
                                Icon(
                                    imageVector = if (passwordVisible) Icons.Default.VisibilityOff else Icons.Default.Visibility,
                                    contentDescription = if (passwordVisible) "隐藏密码" else "显示密码"
                                )
                            }
                        },
                        modifier = Modifier.fillMaxWidth()
                    )

                    OutlinedTextField(
                        value = state.authDeviceName,
                        onValueChange = onDeviceNameChange,
                        label = { Text("本机名称（可选）") },
                        placeholder = { Text("例如：我的 Android 手机") },
                        singleLine = true,
                        enabled = !state.isSubmittingAuth,
                        modifier = Modifier.fillMaxWidth()
                    )

                    if (!state.healthCheckMessage.isNullOrBlank()) {
                        BannerCard(
                            icon = Icons.Default.CheckCircle,
                            title = "连通性测试通过",
                            message = state.healthCheckMessage,
                            containerColor = StatusColors.OnlineContainer,
                            contentColor = StatusColors.Online
                        )
                    }

                    if (!state.authError.isNullOrBlank()) {
                        BannerCard(
                            icon = Icons.Default.ErrorOutline,
                            title = if (isRegister) "注册失败" else "登录失败",
                            message = state.authError,
                            containerColor = StatusColors.ErrorContainer,
                            contentColor = StatusColors.Error
                        )
                    }

                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.spacedBy(10.dp)
                    ) {
                        OutlinedButton(
                            onClick = onCheckHealth,
                            enabled = !state.isCheckingHealth && !state.isSubmittingAuth,
                            modifier = Modifier
                                .weight(1f)
                                .height(48.dp)
                        ) {
                            if (state.isCheckingHealth) {
                                CircularProgressIndicator(
                                    modifier = Modifier.size(18.dp),
                                    strokeWidth = 2.dp
                                )
                            } else {
                                Text("测试连接")
                            }
                        }

                        Button(
                            onClick = onSubmitAuth,
                            enabled = !state.isSubmittingAuth && !state.isCheckingHealth,
                            modifier = Modifier
                                .weight(1.5f)
                                .height(48.dp)
                        ) {
                            if (state.isSubmittingAuth) {
                                CircularProgressIndicator(
                                    modifier = Modifier.size(18.dp),
                                    strokeWidth = 2.dp,
                                    color = MaterialTheme.colorScheme.onPrimary
                                )
                                Spacer(modifier = Modifier.width(8.dp))
                                Text(if (isRegister) "注册中..." else "登录中...")
                            } else {
                                Text(if (isRegister) "注册并进入" else "登录")
                            }
                        }
                    }
                }
            }

            Row(
                verticalAlignment = Alignment.CenterVertically,
                modifier = Modifier.padding(horizontal = 4.dp)
            ) {
                Icon(
                    imageVector = Icons.Default.Lock,
                    contentDescription = null,
                    tint = if (BuildConfig.ALLOW_CLEARTEXT_HTTP) StatusColors.Warning else StatusColors.Online,
                    modifier = Modifier.size(16.dp)
                )
                Spacer(modifier = Modifier.width(6.dp))
                Text(
                    text = if (BuildConfig.ALLOW_CLEARTEXT_HTTP) {
                        "Debug 调试版允许本地 HTTP 测试地址；正式 Release 版强制 HTTPS。"
                    } else {
                        "正式版强制使用 HTTPS 加密连接。"
                    },
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant
                )
            }
        }
    }
}
