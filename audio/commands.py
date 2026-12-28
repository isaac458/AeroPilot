"""Recognize explicit voice controls before forwarding task corrections."""
import re


def voice_command(text):
    normalized = re.sub(r"[\s.!،؟?]+$", "", text.strip().casefold())
    commands = {
        "stop": {"stop", "stop task", "stop it", "arrête", "arrêtez", "para", "detente", "stopp", "dur", "стоп", "停止",
                 "حبس", "اوقف", "خلاص", "توقف", "وقف", "أوقف المهمة", "إيقاف المهمة"},
        "pause": {"pause", "pause task", "wait", "hold on", "attends", "espera", "استنى", "استنا", "interrupT".casefold(), "وقف مؤقت", "إيقاف مؤقت", "انتظر"},
        "resume": {"resume", "resume task", "continue task", "استأنف", "كمل", "تابع المهمة"},
    }
    return next((action for action, phrases in commands.items() if normalized in phrases), None)
