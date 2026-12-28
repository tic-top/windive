from dataclasses import replace

KEPT_SESSIONS = 5


class Memory:
    def __init__(self):
        self.forget()

    def forget(self):
        self.sessions = []
        self.next_session = 1
        self.next_task = 1

    def reserve_task(self, wanted):
        number = max(wanted, self.next_task)
        self.next_task = number + 1
        return number

    def join(self, session):
        session.earlier = [old for old in self.sessions if old.items][-KEPT_SESSIONS:]
        unused = [old for old in self.sessions if not old.items and not old.ended]
        session.session = self.next_session
        self.next_session += 1
        session.book.reserve = self.reserve_task
        tasks = {}
        for old in session.earlier:
            for task in old.book.tasks.values():
                if task.id not in tasks or old.book.changed(task):
                    tasks[task.id] = replace(task, voice="", notes=list(task.notes), state="paused" if task.open else task.state)
        session.book.carry(tasks)
        self.sessions = sorted([*session.earlier, *unused, session], key=lambda known: known.session)
