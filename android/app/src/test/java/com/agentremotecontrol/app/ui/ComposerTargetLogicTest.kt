package com.agentremotecontrol.app.ui

import com.agentremotecontrol.app.data.AgentProvider
import com.agentremotecontrol.app.data.CommandAction
import com.agentremotecontrol.app.data.SessionDto
import com.agentremotecontrol.app.data.WorkspaceDto
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class ComposerTargetLogicTest {

    private val codexWorkspace = WorkspaceDto(
        workspaceId = "ws-default-codex",
        displayName = "Default Codex",
        provider = AgentProvider.CODEX
    )

    private val antigravityWorkspace = WorkspaceDto(
        workspaceId = "ws-default-antigravity",
        displayName = "Default Antigravity",
        provider = AgentProvider.ANTIGRAVITY
    )

    private val secondAntigravityWorkspace = WorkspaceDto(
        workspaceId = "ws-antigravity-2",
        displayName = "Second Antigravity",
        provider = AgentProvider.ANTIGRAVITY
    )

    private fun startComposer(
        workspaceId: String = codexWorkspace.workspaceId,
        workspaceDisplayName: String = codexWorkspace.displayName,
        provider: String = AgentProvider.CODEX,
        text: String = "run tests"
    ): ComposerState = ComposerState(
        visible = true,
        draftKey = "start:pc-1",
        commandId = "cmd-initial",
        action = CommandAction.START,
        pcId = "pc-1",
        pcDisplayName = "Dev PC",
        workspaceId = workspaceId,
        workspaceDisplayName = workspaceDisplayName,
        provider = provider,
        sessionId = "sess-1",
        text = text
    )

    @Test
    fun switchToAntigravityAndBackSelectsCompatibleWorkspaces() {
        val workspaces = listOf(codexWorkspace, antigravityWorkspace)
        val initial = startComposer()

        val switchedToAntigravity = ComposerTargetLogic.selectProvider(
            composer = initial,
            provider = AgentProvider.ANTIGRAVITY,
            availableWorkspaces = workspaces,
            newCommandId = { "cmd-ag" }
        )

        assertEquals(AgentProvider.ANTIGRAVITY, switchedToAntigravity.provider)
        assertEquals(antigravityWorkspace.workspaceId, switchedToAntigravity.workspaceId)
        assertEquals(antigravityWorkspace.displayName, switchedToAntigravity.workspaceDisplayName)
        assertEquals("cmd-ag", switchedToAntigravity.commandId)
        assertNull(switchedToAntigravity.error)
        assertNull(ComposerTargetLogic.validateForSubmission(switchedToAntigravity, workspaces))

        val switchedBackToCodex = ComposerTargetLogic.selectProvider(
            composer = switchedToAntigravity,
            provider = AgentProvider.CODEX,
            availableWorkspaces = workspaces,
            newCommandId = { "cmd-codex" }
        )

        assertEquals(AgentProvider.CODEX, switchedBackToCodex.provider)
        assertEquals(codexWorkspace.workspaceId, switchedBackToCodex.workspaceId)
        assertEquals(codexWorkspace.displayName, switchedBackToCodex.workspaceDisplayName)
        assertEquals("cmd-codex", switchedBackToCodex.commandId)
        assertNull(switchedBackToCodex.error)
        assertNull(ComposerTargetLogic.validateForSubmission(switchedBackToCodex, workspaces))
    }

    @Test
    fun selectProviderPreservesCompatibleCurrentWorkspaceChoice() {
        val workspaces = listOf(codexWorkspace, antigravityWorkspace, secondAntigravityWorkspace)
        val initial = startComposer(
            workspaceId = secondAntigravityWorkspace.workspaceId,
            workspaceDisplayName = secondAntigravityWorkspace.displayName,
            provider = AgentProvider.ANTIGRAVITY
        )

        val updated = ComposerTargetLogic.selectProvider(
            composer = initial,
            provider = AgentProvider.ANTIGRAVITY,
            availableWorkspaces = workspaces,
            newCommandId = { "cmd-new" }
        )

        assertEquals(secondAntigravityWorkspace.workspaceId, updated.workspaceId)
        assertEquals(secondAntigravityWorkspace.displayName, updated.workspaceDisplayName)
        assertEquals("cmd-initial", updated.commandId)
        assertNull(updated.error)
    }

    @Test
    fun switchToProviderWithoutMatchingWorkspaceClearsSelectionAndBlocksValidation() {
        val workspaces = listOf(codexWorkspace)
        val initial = startComposer()

        val switched = ComposerTargetLogic.selectProvider(
            composer = initial,
            provider = AgentProvider.ANTIGRAVITY,
            availableWorkspaces = workspaces,
            newCommandId = { "cmd-missing" }
        )

        assertEquals(AgentProvider.ANTIGRAVITY, switched.provider)
        assertEquals("", switched.workspaceId)
        assertEquals("", switched.workspaceDisplayName)
        assertNotNull(switched.error)
        assertTrue(switched.error!!.contains("Antigravity"))

        val validationError = ComposerTargetLogic.validateForSubmission(switched, workspaces)
        assertNotNull(validationError)
        assertTrue(validationError!!.contains("Antigravity"))

        val restored = ComposerTargetLogic.selectProvider(
            composer = switched,
            provider = AgentProvider.CODEX,
            availableWorkspaces = workspaces,
            newCommandId = { "cmd-restored" }
        )

        assertEquals(codexWorkspace.workspaceId, restored.workspaceId)
        assertEquals(AgentProvider.CODEX, restored.provider)
        assertNull(restored.error)
        assertNull(ComposerTargetLogic.validateForSubmission(restored, workspaces))
    }

    @Test
    fun explicitWorkspaceSelectionSyncsAuthoritativeProvider() {
        val initial = startComposer()

        val selected = ComposerTargetLogic.selectWorkspace(
            composer = initial,
            workspace = antigravityWorkspace,
            newCommandId = { "cmd-ws" }
        )

        assertEquals(antigravityWorkspace.workspaceId, selected.workspaceId)
        assertEquals(antigravityWorkspace.displayName, selected.workspaceDisplayName)
        assertEquals(AgentProvider.ANTIGRAVITY, selected.provider)
        assertEquals("cmd-ws", selected.commandId)
        assertNull(selected.error)
    }

    @Test
    fun continueSessionIsNotRetargetedAndMismatchedDraftIsBlockedOnValidation() {
        val workspaces = listOf(codexWorkspace, antigravityWorkspace)
        val continueState = startComposer(
            workspaceId = codexWorkspace.workspaceId,
            workspaceDisplayName = codexWorkspace.displayName,
            provider = AgentProvider.CODEX
        ).copy(
            draftKey = "continue:pc-1:sess-1",
            action = CommandAction.CONTINUE
        )

        val unchanged = ComposerTargetLogic.selectProvider(
            composer = continueState,
            provider = AgentProvider.ANTIGRAVITY,
            availableWorkspaces = workspaces,
            newCommandId = { "cmd-should-not-change" }
        )
        assertEquals(continueState, unchanged)

        val mismatchedDraft = startComposer(
            workspaceId = codexWorkspace.workspaceId,
            workspaceDisplayName = codexWorkspace.displayName,
            provider = AgentProvider.ANTIGRAVITY
        )
        val mismatchError = ComposerTargetLogic.validateForSubmission(mismatchedDraft, workspaces)
        assertNotNull(mismatchError)
        assertTrue(mismatchError!!.contains("Codex"))
        assertTrue(mismatchError.contains("Antigravity"))
    }

    @Test
    fun continueSessionBlocksMissingOrObservedWorkspaceIncludingStaleComposer() {
        val workspaces = listOf(codexWorkspace)

        val observedContinue = startComposer(
            workspaceId = "codex-observed",
            workspaceDisplayName = "codex-observed",
            provider = AgentProvider.CODEX
        ).copy(
            draftKey = "continue:pc-1:sess-observed",
            action = CommandAction.CONTINUE
        )
        val observedError = ComposerTargetLogic.validateForSubmission(observedContinue, workspaces)
        assertNotNull(observedError)
        assertTrue(observedError!!.contains("授权"))

        val blankWorkspaceContinue = observedContinue.copy(workspaceId = "")
        val blankError = ComposerTargetLogic.validateForSubmission(blankWorkspaceContinue, workspaces)
        assertNotNull(blankError)
        assertTrue(blankError!!.contains("授权"))

        val staleContinue = startComposer(
            workspaceId = "ws-removed",
            workspaceDisplayName = "Removed",
            provider = AgentProvider.CODEX
        ).copy(
            draftKey = "continue:pc-1:sess-stale",
            action = CommandAction.CONTINUE
        )
        val staleError = ComposerTargetLogic.validateForSubmission(staleContinue, workspaces)
        assertNotNull(staleError)
        assertTrue(staleError!!.contains("授权"))
    }

    @Test
    fun evaluateSessionContinueAllowsQueuedFollowUpOnAuthorizedRunningAndCompletedSessions() {
        val workspaces = listOf(codexWorkspace)

        val runningSession = SessionDto(
            sessionId = "native-codex:sess-running",
            workspaceId = codexWorkspace.workspaceId,
            provider = AgentProvider.CODEX,
            title = "Running task",
            status = "running"
        )
        val runningEval = ComposerTargetLogic.evaluateSessionContinue(runningSession, workspaces)
        assertTrue(runningEval.canContinue)
        assertTrue(runningEval.isQueuedFollowUp)
        assertNull(runningEval.blockReason)

        val completedSession = runningSession.copy(
            sessionId = "native-codex:sess-done",
            status = "completed"
        )
        val completedEval = ComposerTargetLogic.evaluateSessionContinue(completedSession, workspaces)
        assertTrue(completedEval.canContinue)
        assertFalse(completedEval.isQueuedFollowUp)

        val runningComposer = startComposer(
            workspaceId = codexWorkspace.workspaceId,
            workspaceDisplayName = codexWorkspace.displayName,
            provider = AgentProvider.CODEX
        ).copy(
            draftKey = "continue:pc-1:${runningSession.sessionId}",
            action = CommandAction.CONTINUE,
            sessionId = runningSession.sessionId,
            targetSessionBusy = true
        )
        assertNull(
            ComposerTargetLogic.validateForSubmission(
                composer = runningComposer,
                availableWorkspaces = workspaces,
                availableSessions = listOf(runningSession)
            )
        )
    }

    @Test
    fun continueChecksScopedAntigravityPendingConfirmationUnknownNativeCodexAndStaleWorkspaceDraft() {
        val workspaces = listOf(codexWorkspace, antigravityWorkspace)

        val nativeAntigravity = SessionDto(
            sessionId = "native-antigravity:sess-ag",
            workspaceId = antigravityWorkspace.workspaceId,
            provider = AgentProvider.ANTIGRAVITY,
            status = "idle"
        )
        val agEval = ComposerTargetLogic.evaluateSessionContinue(nativeAntigravity, workspaces)
        assertTrue(agEval.canContinue)
        assertFalse(ComposerTargetLogic.evaluateSessionContinue(nativeAntigravity, listOf(codexWorkspace)).canContinue)
        val agComposer = startComposer(
            workspaceId = antigravityWorkspace.workspaceId,
            workspaceDisplayName = antigravityWorkspace.displayName,
            provider = AgentProvider.ANTIGRAVITY
        ).copy(
            action = CommandAction.CONTINUE,
            sessionId = nativeAntigravity.sessionId
        )
        assertNull(ComposerTargetLogic.validateForSubmission(agComposer, workspaces, listOf(nativeAntigravity)))

        val fullWorkspace = antigravityWorkspace.copy(workspaceId = "ws-full-antigravity")
        val authorizedNative = nativeAntigravity.copy(workspaceId = fullWorkspace.workspaceId)
        val fullComposer = agComposer.copy(workspaceId = fullWorkspace.workspaceId)
        assertTrue(ComposerTargetLogic.evaluateSessionContinue(authorizedNative, listOf(fullWorkspace)).canContinue)
        assertNull(ComposerTargetLogic.validateForSubmission(fullComposer, listOf(fullWorkspace), listOf(authorizedNative)))

        val pendingConfirmSession = SessionDto(
            sessionId = "native-codex:sess-confirm",
            workspaceId = codexWorkspace.workspaceId,
            provider = AgentProvider.CODEX,
            status = "pending_confirmation"
        )
        val pendingEval = ComposerTargetLogic.evaluateSessionContinue(pendingConfirmSession, workspaces)
        assertFalse(pendingEval.canContinue)
        val pendingComposer = startComposer(
            workspaceId = codexWorkspace.workspaceId,
            workspaceDisplayName = codexWorkspace.displayName,
            provider = AgentProvider.CODEX
        ).copy(
            action = CommandAction.CONTINUE,
            sessionId = pendingConfirmSession.sessionId
        )
        assertNotNull(ComposerTargetLogic.validateForSubmission(pendingComposer, workspaces, listOf(pendingConfirmSession)))

        val unknownCodexSession = SessionDto(
            sessionId = "native-codex:sess-unknown",
            workspaceId = codexWorkspace.workspaceId,
            provider = AgentProvider.CODEX,
            status = "unknown"
        )
        val unknownEval = ComposerTargetLogic.evaluateSessionContinue(unknownCodexSession, workspaces)
        assertFalse(unknownEval.canContinue)
        val unknownComposer = pendingComposer.copy(sessionId = unknownCodexSession.sessionId)
        assertNotNull(ComposerTargetLogic.validateForSubmission(unknownComposer, workspaces, listOf(unknownCodexSession)))

        val movedLiveSession = SessionDto(
            sessionId = "native-codex:sess-moved",
            workspaceId = secondAntigravityWorkspace.workspaceId,
            provider = AgentProvider.ANTIGRAVITY,
            status = "idle"
        )
        val staleDraftComposer = startComposer(
            workspaceId = codexWorkspace.workspaceId,
            workspaceDisplayName = codexWorkspace.displayName,
            provider = AgentProvider.CODEX
        ).copy(
            action = CommandAction.CONTINUE,
            sessionId = movedLiveSession.sessionId
        )
        assertNotNull(
            ComposerTargetLogic.validateForSubmission(
                composer = staleDraftComposer,
                availableWorkspaces = workspaces + secondAntigravityWorkspace,
                availableSessions = listOf(movedLiveSession)
            )
        )
    }
}
